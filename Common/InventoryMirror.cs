using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// The anti-cheat's own copy of each player's real inventory, kept on the server by delta sync.
///
/// Why: vanilla only syncs a slot when it differs from a comparison copy kept by the client (Main.clientPlayer).
/// Editing both the real stack and that copy with Cheat Engine hides the edit from the server. The client half of
/// this mod reads the real slots itself and sends them over its own channel, so the ledger audits what the player
/// really has.
///
/// Protocol (all client -> server unless noted; TCP keeps order and never drops, so diffs are enough):
/// <list type="bullet">
/// <item>Full(seq): all non-empty slots. Sent on world entry and when the server asks for a resync.</item>
/// <item>Diff(seq): only the slots that changed since the last packet sent (seq = previous + 1). Nothing is sent if nothing changed.</item>
/// <item>Checksum(seq, hash): every second, hash of the real slots read at that moment. A mismatch with the mirror triggers a resync.
///       Found in testing: a Cheat Engine search for a stack value also finds this mod's own copy of the last state sent;
///       editing the real item and that copy hid the change from the diff. Hashing the live read closes it.</item>
/// <item>ResyncRequest (server -> client): on a sequence gap or checksum mismatch.</item>
/// </list>
/// </summary>
public sealed class InventoryMirror : ModSystem
{
	private const int ChecksumIntervalTicks = 60;
	private const int ResyncCooldownTicks = 60;

	// ---------------------------------------------------------------- server state

	private sealed class Mirror
	{
		public SlotItem[] Slots;
		public int LastSeq;
		public bool Ready;
		public long LastResyncRequest = long.MinValue / 2;
	}

	private static readonly Mirror[] mirrors = new Mirror[Main.maxPlayers];

	// ---------------------------------------------------------------- client state

	private static SlotItem[] lastSent;
	private static SlotItem[] clientBuffer;
	private static int clientSeq;
	private static bool resyncRequested;
	private uint ticks;

	public override void OnWorldLoad() => ResetClient();

	public override void OnWorldUnload()
	{
		ResetClient();
		Array.Clear(mirrors);
	}

	public override void Unload()
	{
		ResetClient();
		Array.Clear(mirrors);
	}

	private static void ResetClient()
	{
		lastSent = null;
		clientBuffer = null;
		clientSeq = 0;
		resyncRequested = false;
	}

	// =================================================================== client

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu)
			return;
		if (!ModContent.GetInstance<AntiCheatConfig>().InventoryScannerEnabled) {
			lastSent = null; // send a full state again when the scanner is turned back on
			return;
		}

		int length = InventorySlots.Layout.Length;
		if (clientBuffer == null || clientBuffer.Length != length)
			clientBuffer = new SlotItem[length];
		ReadRealSlots(Main.LocalPlayer, clientBuffer);

		if (lastSent == null || lastSent.Length != length || resyncRequested) {
			resyncRequested = false;
			lastSent = (SlotItem[])clientBuffer.Clone();
			SendState(PacketType.InventoryFull, ++clientSeq, lastSent, null);
		}
		else {
			List<int> changed = null;
			for (int i = 0; i < length; i++) {
				if (clientBuffer[i] != lastSent[i]) {
					(changed ??= new List<int>()).Add(i);
					lastSent[i] = clientBuffer[i];
				}
			}
			if (changed != null)
				SendState(PacketType.InventoryDiff, ++clientSeq, lastSent, changed);
		}

		if (++ticks % ChecksumIntervalTicks == 0) {
			// Hash of the REAL slots read this tick, not of lastSent: a Cheat Engine search can also find (and edit)
			// lastSent, which would hide a change from the diff. The server compares this with its mirror.
			ModPacket packet = Mod.GetPacket();
			packet.Write((byte)PacketType.InventoryChecksum);
			packet.Write(clientSeq);
			packet.Write(InventoryReportHash.HashSnapshot(clientBuffer));
			packet.Send();
		}
	}

	/// <summary>Reads the real slots. The cursor item lives in Main.mouseItem (slot 58 is only a copy for syncing).</summary>
	private static void ReadRealSlots(Player player, SlotItem[] buffer)
	{
		InventorySlots.Snapshot(player, buffer);
		if (!Main.mouseItem.IsAir) {
			int mouse = Array.IndexOf(InventorySlots.Layout, new SlotRef(Container.Inventory, InventorySlots.MouseSlot));
			if (mouse >= 0)
				buffer[mouse] = SlotItem.Of(Main.mouseItem);
		}
	}

	/// <summary>Full: every non-empty slot. Diff: the listed slots, including ones that became empty.</summary>
	private void SendState(PacketType type, int seq, SlotItem[] state, List<int> indices)
	{
		ModPacket packet = Mod.GetPacket();
		packet.Write((byte)type);
		packet.Write((short)state.Length);
		packet.Write(seq);
		if (indices == null) {
			indices = new List<int>();
			for (int i = 0; i < state.Length; i++)
				if (!state[i].IsAir)
					indices.Add(i);
		}
		packet.Write((short)indices.Count);
		foreach (int i in indices) {
			SlotItem s = state[i];
			packet.Write((short)i);
			packet.Write(s.IsAir ? 0 : s.Type);
			packet.Write(s.IsAir ? 0 : s.Prefix);
			packet.Write(s.IsAir ? 0 : s.Stack);
		}
		packet.Send();
	}

	public static void ReceiveResyncRequest()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient)
			resyncRequested = true;
	}

	// =================================================================== server

	public static void ReceiveState(BinaryReader reader, int whoAmI, bool full, Mod mod)
	{
		int layoutLength = reader.ReadInt16();
		int seq = reader.ReadInt32();
		int count = reader.ReadInt16();
		var entries = new (int index, SlotItem item)[count];
		for (int i = 0; i < count; i++)
			entries[i] = (reader.ReadInt16(), new SlotItem(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()));

		if (Main.netMode != NetmodeID.Server || whoAmI < 0 || whoAmI >= Main.maxPlayers)
			return;
		int length = InventorySlots.Layout.Length;
		if (layoutLength != length)
			return; // different container layout (should not happen: same mods on both sides)

		Mirror m = mirrors[whoAmI] ??= new Mirror();
		if (full) {
			m.Slots = new SlotItem[length];
			m.Ready = true;
		}
		else if (!m.Ready || seq != m.LastSeq + 1) {
			RequestResync(whoAmI, m, mod, m.Ready ? $"secuencia {seq}, esperaba {m.LastSeq + 1}" : "sin estado inicial");
			return;
		}

		foreach ((int index, SlotItem item) in entries)
			if (index >= 0 && index < length)
				m.Slots[index] = item.IsAir ? default : item;
		m.LastSeq = seq;
	}

	public static void ReceiveChecksum(BinaryReader reader, int whoAmI, Mod mod)
	{
		int seq = reader.ReadInt32();
		ulong hash = reader.ReadUInt64();
		if (Main.netMode != NetmodeID.Server || whoAmI < 0 || whoAmI >= Main.maxPlayers)
			return;
		Mirror m = mirrors[whoAmI];
		if (m == null || !m.Ready)
			return;
		if (seq != m.LastSeq || InventoryReportHash.HashSnapshot(m.Slots) != hash)
			RequestResync(whoAmI, m, mod, "checksum distinto");
	}

	private static void RequestResync(int whoAmI, Mirror m, Mod mod, string why)
	{
		long now = Main.GameUpdateCount;
		if (now - m.LastResyncRequest < ResyncCooldownTicks)
			return;
		m.LastResyncRequest = now;
		m.Ready = false; // audit pauses for this player until the full state arrives
		if (ModContent.GetInstance<AntiCheatConfig>().VerboseLog)
			ViolationLog.Write("RESYNC", $"{ViolationLog.DescribePlayer(whoAmI)}: espejo de inventario resincronizado ({why})");
		ModPacket packet = mod.GetPacket();
		packet.Write((byte)PacketType.InventoryResyncRequest);
		packet.Send(toClient: whoAmI);
	}

	/// <summary>Server: the mirrored real inventory of a player, or null while it is not available.</summary>
	public static SlotItem[] Get(int whoAmI) =>
		whoAmI >= 0 && whoAmI < Main.maxPlayers && mirrors[whoAmI] is { Ready: true } m ? m.Slots : null;

	public static void Reset(int whoAmI)
	{
		if (whoAmI >= 0 && whoAmI < Main.maxPlayers)
			mirrors[whoAmI] = null;
	}

	/// <summary>Self-test: makes the mirror equal to a (simulated) player's slots.</summary>
	internal static void SetFromPlayer(int whoAmI, Player player)
	{
		var slots = new SlotItem[InventorySlots.Layout.Length];
		InventorySlots.Snapshot(player, slots);
		mirrors[whoAmI] = new Mirror { Slots = slots, Ready = true };
	}

	/// <summary>Server: fills per-key totals and a slot snapshot from the mirror. False if the mirror is not ready.</summary>
	public static bool Capture(int whoAmI, Dictionary<ItemKey, long> totals, SlotItem[] snapshot)
	{
		SlotItem[] slots = Get(whoAmI);
		if (slots == null || slots.Length != snapshot.Length)
			return false;
		totals.Clear();
		for (int i = 0; i < slots.Length; i++) {
			SlotItem s = slots[i];
			snapshot[i] = s;
			if (s.IsAir)
				continue;
			ItemKey key = ItemKey.From(s.Type, s.Prefix, s.Stack, out long amount);
			totals[key] = totals.GetValueOrDefault(key) + amount;
		}
		return true;
	}
}

/// <summary>64-bit snapshot hash (MurmurHash3 fmix64 over two packed words per slot). Cheap and allocation-free.</summary>
public static class InventoryReportHash
{
	public static ulong HashSnapshot(SlotItem[] slots)
	{
		ulong hash = 0x9E3779B97F4A7C15UL;
		if (slots == null)
			return hash;
		for (int i = 0; i < slots.Length; i++) {
			SlotItem s = slots[i];
			if (s.IsAir)
				continue;
			ulong a = ((ulong)(uint)s.Type << 32) | (uint)s.Stack;
			ulong b = ((ulong)(uint)i << 32) | (uint)s.Prefix;
			hash = Fmix64(hash ^ Fmix64(a ^ Fmix64(b)));
		}
		return hash;
	}

	private static ulong Fmix64(ulong k)
	{
		unchecked {
			k ^= k >> 33;
			k *= 0xFF51AFD7ED558CCDUL;
			k ^= k >> 33;
			k *= 0xC4CEB9FE1A85EC53UL;
			k ^= k >> 33;
		}
		return k;
	}
}

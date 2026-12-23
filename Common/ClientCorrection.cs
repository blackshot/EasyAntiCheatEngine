using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

public enum PacketType : byte
{
	Correction,
	CheatEngineDetected,
	ScannerHeartbeat,
	InventoryFull,
	InventoryDiff,
	InventoryChecksum,
	InventoryResyncRequest,
}

/// <summary>
/// Vanilla clients ignore server updates to their own inventory, so reverting needs this small client half.
/// The server sends a list of operations; the client applies them and re-syncs the touched slots, after
/// which the server ledger sees the totals go back to the legitimate amount.
/// </summary>
public static class ClientCorrection
{
	public enum OpKind : byte
	{
		/// <summary>Put the slot back to what it held before (or reduce its stack). Guarded by the expected current item.</summary>
		SetSlot,
		/// <summary>Remove an amount of an item from wherever it is (coins: amount in copper).</summary>
		Remove,
	}

	public readonly record struct Op(OpKind Kind, SlotRef Slot, int ExpectType, int ExpectPrefix, SlotItem NewItem, long Amount);

	// ---------------------------------------------------------------- server

	public static void Send(Mod mod, int toPlayer, List<Op> ops)
	{
		ModPacket packet = mod.GetPacket();
		packet.Write((byte)PacketType.Correction);
		packet.Write((byte)Math.Min(ops.Count, 255));
		for (int i = 0; i < ops.Count && i < 255; i++) {
			Op op = ops[i];
			packet.Write((byte)op.Kind);
			packet.Write((byte)op.Slot.Container);
			packet.Write((short)op.Slot.Index);
			packet.Write(op.ExpectType);
			packet.Write(op.ExpectPrefix);
			packet.Write(op.NewItem.Type);
			packet.Write(op.NewItem.Prefix);
			packet.Write(op.NewItem.Stack);
			packet.Write(op.Amount);
		}
		packet.Send(toClient: toPlayer);
	}

	// ---------------------------------------------------------------- client

	public static void Receive(BinaryReader reader)
	{
		int count = reader.ReadByte();
		var ops = new List<Op>(count);
		for (int i = 0; i < count; i++) {
			var kind = (OpKind)reader.ReadByte();
			var slot = new SlotRef((Container)reader.ReadByte(), reader.ReadInt16());
			int expectType = reader.ReadInt32();
			int expectPrefix = reader.ReadInt32();
			var newItem = new SlotItem(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
			long amount = reader.ReadInt64();
			ops.Add(new Op(kind, slot, expectType, expectPrefix, newItem, amount));
		}

		if (Main.netMode != NetmodeID.MultiplayerClient)
			return;

		Player player = Main.LocalPlayer;
		var touched = new HashSet<SlotRef>();
		bool coinsTouched = false;

		foreach (Op op in ops) {
			if (op.Kind == OpKind.SetSlot && TrySetSlot(player, op))
				touched.Add(op.Slot);
			else if (op.ExpectType == ItemKey.CoinType)
				coinsTouched |= player.BuyItem((int)Math.Min(op.Amount, int.MaxValue));
			else
				RemoveAnywhere(player, op.ExpectType, op.ExpectPrefix, op.Amount, touched);
		}

		if (coinsTouched) {
			// BuyItem may touch any coin slot and make change; resync every container it can use.
			foreach (SlotRef s in InventorySlots.Layout)
				if (s.Container is Container.Inventory or Container.Bank1 or Container.Bank2 or Container.Bank3 or Container.Bank4)
					touched.Add(s);
		}

		foreach (SlotRef s in touched) {
			if (InventorySlots.IsModded(s.Container))
				continue; // tModLoader syncs modded accessory slots on its own
			Item item = InventorySlots.Get(player, s);
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, Main.myPlayer, InventorySlots.VanillaSlotId(s), item?.prefix ?? 0);
		}
	}

	private static bool IsMouse(SlotRef s) => s.Container == Container.Inventory && s.Index == InventorySlots.MouseSlot;

	/// <summary>The cursor item lives in Main.mouseItem and is mirrored to inventory[58] for syncing.</summary>
	private static Item Resolve(Player player, SlotRef s)
	{
		if (IsMouse(s) && !Main.mouseItem.IsAir)
			return Main.mouseItem;
		return InventorySlots.Get(player, s);
	}

	private static void Store(Player player, SlotRef s, Item item)
	{
		if (IsMouse(s) && !Main.mouseItem.IsAir) {
			Main.mouseItem = item;
			player.inventory[InventorySlots.MouseSlot] = item.Clone();
			return;
		}
		InventorySlots.Set(player, s, item);
	}

	private static bool TrySetSlot(Player player, Op op)
	{
		Item current = Resolve(player, op.Slot);
		if (current == null || current.IsAir || current.type != op.ExpectType || current.prefix != op.ExpectPrefix)
			return false; // slot changed since the server looked; fall back to Remove

		var replacement = new Item();
		if (!op.NewItem.IsAir) {
			replacement.SetDefaults(op.NewItem.Type);
			replacement.stack = Math.Min(op.NewItem.Stack, Math.Max(1, replacement.maxStack));
			if (op.NewItem.Prefix > 0)
				replacement.Prefix(op.NewItem.Prefix);
		}
		Store(player, op.Slot, replacement);
		return true;
	}

	private static void RemoveAnywhere(Player player, int type, int prefix, long amount, HashSet<SlotRef> touched)
	{
		long left = amount;

		// Cursor first: right after an edit the item is often being held.
		if (!Main.mouseItem.IsAir && Main.mouseItem.type == type && Main.mouseItem.prefix == prefix) {
			left -= Take(Main.mouseItem, left);
			player.inventory[InventorySlots.MouseSlot] = Main.mouseItem.Clone();
			touched.Add(new SlotRef(Container.Inventory, InventorySlots.MouseSlot));
		}

		foreach (SlotRef s in InventorySlots.Layout) {
			if (left <= 0)
				break;
			Item item = InventorySlots.Get(player, s);
			if (item == null || item.IsAir || item.type != type || item.prefix != prefix)
				continue;
			left -= Take(item, left);
			touched.Add(s);
		}
	}

	private static long Take(Item item, long max)
	{
		int n = (int)Math.Min(item.stack, max);
		item.stack -= n;
		if (item.stack <= 0)
			item.TurnToAir();
		return n;
	}
}

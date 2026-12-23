using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Server-side engine.
/// 1. <see cref="HijackGetData"/> peeks at client packets that move items from the world into a player
///    (world item pickups, chest / mannequin / hat rack withdrawals). The state *before* vanilla applies the
///    packet is remembered, and next tick the real outcome is turned into credits for that player.
/// 2. <see cref="PostUpdateEverything"/> compares every player's real totals with its ledger, pays increases
///    with credits/rules and handles what stays unexplained (log + revert + lockdown + kick).
/// </summary>
public sealed partial class AntiCheatSystem : ModSystem
{
	// Vanilla message ids (Terraria.ID.MessageID)
	private const byte MsgSyncItem = 21;
	private const byte MsgSyncChestItem = 32;
	private const byte MsgQuickStackChests = 85;
	private const byte MsgItemFrameTryPlacing = 89;
	private const byte MsgInstancedItem = 90;
	private const byte MsgDisplayDollItemSync = 121;
	private const byte MsgWeaponsRackTryPlacing = 123;
	private const byte MsgHatRackItemSync = 124;
	private const byte MsgFoodPlatterTryPlacing = 133;
	private const byte MsgSyncItemsWithShimmer = 145;
	private const byte MsgSyncItemCannotBeTakenByEnemies = 148;

	private const int WarmupTicks = 180;
	private const int MaxHintedSlots = 32;

	private enum ObservationKind { WorldItem, Chest, TileEntity }

	private sealed class Observation
	{
		public int Player;
		public ObservationKind Kind;
		public int Index;
		public int Slot;
		public SlotItem[] Before;
		public Vector2 Position;
	}

	private static readonly FieldInfo DollItems = typeof(TEDisplayDoll).GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance);
	private static readonly FieldInfo DollDyes = typeof(TEDisplayDoll).GetField("_dyes", BindingFlags.NonPublic | BindingFlags.Instance);
	private static readonly FieldInfo HatRackItems = typeof(TEHatRack).GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance);
	private static readonly FieldInfo HatRackDyes = typeof(TEHatRack).GetField("_dyes", BindingFlags.NonPublic | BindingFlags.Instance);

	private readonly PlayerLedger[] ledgers = new PlayerLedger[Main.maxPlayers];
	private readonly List<Observation> observations = new();
	private readonly object observationLock = new();
	private readonly int[] bobbers = new int[Main.maxPlayers];
	private readonly List<string> why = new();
	private HashSet<int> ignoredTypes = new();

	private static long Now => testClock ?? Main.GameUpdateCount;

	private static AntiCheatConfig Config => ModContent.GetInstance<AntiCheatConfig>();

	public override void Unload()
	{
		InventorySlots.Unload();
		RecipeIndex.Unload();
		Quarantine.Unload();
		StationCheck.Unload();
	}

	public override void OnWorldUnload()
	{
		Array.Clear(ledgers);
		observations.Clear();
	}

	// =================================================================== public API


	/// <summary>
	/// Server-side: declares that <paramref name="player"/> legitimately received an item that will show up in
	/// its inventory soon (e.g. a mod handing items directly to the player). Used by the Magic Storage
	/// integration and exposed to other mods through Mod.Call("GrantCredit", ...).
	/// </summary>
	public void GrantCredit(int player, int type, int prefix, long stack, string reason)
	{
		if (Main.netMode != NetmodeID.Server || player < 0 || player >= Main.maxPlayers || type <= 0 || stack <= 0)
			return;
		PlayerLedger ledger = ledgers[player];
		if (ledger == null)
			return;
		ItemKey key = ItemKey.From(type, prefix, stack, out long amount);
		lock (observationLock) // may be called from another mod's code path; keep it consistent with packet handling
			ledger.AddCredit(key, amount, Now, Config.CreditLifetimeTicks, reason);
	}

	// =================================================================== packet observation

	public override bool HijackGetData(ref byte messageType, ref BinaryReader reader, int playerNumber)
	{
		if (Main.netMode != NetmodeID.Server || playerNumber < 0 || playerNumber >= Main.maxPlayers)
			return false;
		AntiCheatConfig cfg = Config;
		if (!cfg.InventoryScannerEnabled)
			return false;

		PlayerLedger ledger = ledgers[playerNumber];
		bool locked = ledger != null && Now < ledger.LockdownUntil;
		Stream stream = reader.BaseStream;
		long start = stream.Position;
		bool block = false;

		try {
			switch (messageType) {
				case MsgSyncItem:
				case MsgInstancedItem:
				case MsgSyncItemsWithShimmer:
				case MsgSyncItemCannotBeTakenByEnemies: {
					int index = reader.ReadInt16();
					if (index >= 0 && index < Main.maxItems)
						ObserveWorldItem(playerNumber, index);
					else if (index == Main.maxItems && locked)
						block = Blocked(playerNumber, "soltar un item al mundo");
					break;
				}
				case MsgSyncChestItem: {
					int chest = reader.ReadInt16();
					int slot = reader.ReadByte();
					if (locked) {
						block = Blocked(playerNumber, "modificar un cofre");
						// Undo the client's local view of the chest.
						if (chest >= 0 && chest < Main.maxChests && Main.chest[chest] != null)
							NetMessage.SendData(MessageID.SyncChestItem, playerNumber, -1, null, chest, slot);
					}
					else {
						ObserveChest(playerNumber, chest, slot);
					}
					break;
				}
				case MsgDisplayDollItemSync:
				case MsgHatRackItemSync: {
					reader.ReadByte(); // player index (server uses the sender)
					int id = reader.ReadInt32();
					if (locked)
						block = Blocked(playerNumber, "usar un maniquí / perchero");
					else
						ObserveTileEntity(playerNumber, id);
					break;
				}
				case MsgQuickStackChests:
				case MsgItemFrameTryPlacing:
				case MsgWeaponsRackTryPlacing:
				case MsgFoodPlatterTryPlacing:
					if (locked)
						block = Blocked(playerNumber, "guardar items en el mundo");
					break;
			}
		}
		catch (Exception e) {
			Mod.Logger.Debug($"HijackGetData({messageType}) failed to peek: {e.Message}");
		}
		finally {
			stream.Position = start; // never disturb vanilla parsing
		}
		return block;
	}

	private bool Blocked(int player, string action)
	{
		if (Config.VerboseLog)
			ViolationLog.Write("BLOQUEO", $"{ViolationLog.DescribePlayer(player)} intentó {action} durante el bloqueo");
		return true;
	}

	private void ObserveWorldItem(int player, int index)
	{
		Item item = Main.item[index];
		if (item == null || !item.active || item.IsAir)
			return;
		AddObservation(new Observation {
			Player = player, Kind = ObservationKind.WorldItem, Index = index,
			Before = new[] { SlotItem.Of(item) }, Position = item.Center
		});
	}

	private void ObserveChest(int player, int chest, int slot)
	{
		if (chest < 0 || chest >= Main.maxChests || Main.chest[chest] == null || slot < 0 || slot >= Main.chest[chest].item.Length)
			return;
		Chest c = Main.chest[chest];
		AddObservation(new Observation {
			Player = player, Kind = ObservationKind.Chest, Index = chest, Slot = slot,
			Before = new[] { SlotItem.Of(c.item[slot]) }, Position = new Vector2(c.x * 16 + 16, c.y * 16 + 16)
		});
	}

	private void ObserveTileEntity(int player, int id)
	{
		if (!TileEntity.ByID.TryGetValue(id, out TileEntity te))
			return;
		SlotItem[] items = CaptureTileEntity(te);
		if (items == null)
			return;
		AddObservation(new Observation {
			Player = player, Kind = ObservationKind.TileEntity, Index = id,
			Before = items, Position = new Vector2(te.Position.X * 16 + 16, te.Position.Y * 16 + 16)
		});
	}

	private void AddObservation(Observation obs)
	{
		lock (observationLock)
			observations.Add(obs);
	}

	private static SlotItem[] CaptureTileEntity(TileEntity te)
	{
		(FieldInfo items, FieldInfo dyes) = te switch {
			TEDisplayDoll => (DollItems, DollDyes),
			TEHatRack => (HatRackItems, HatRackDyes),
			_ => (null, null)
		};
		if (items?.GetValue(te) is not Item[] a || dyes?.GetValue(te) is not Item[] b)
			return null;
		return a.Concat(b).Select(SlotItem.Of).ToArray();
	}

	/// <summary>Turns last tick's observed packets into credits, now that vanilla has applied them.</summary>
	private void ProcessObservations(AntiCheatConfig cfg)
	{
		long now = Now;
		Observation[] batch;
		lock (observationLock) {
			batch = observations.ToArray();
			observations.Clear();
		}
		foreach (Observation obs in batch) {
			PlayerLedger ledger = ledgers[obs.Player];
			Player p = Main.player[obs.Player];
			if (ledger == null || !p.active)
				continue;

			float range = (obs.Kind == ObservationKind.WorldItem ? cfg.PickupRangeTiles : cfg.ContainerRangeTiles) * 16f;
			bool inRange = Vector2.Distance(p.Center, obs.Position) <= range;

			switch (obs.Kind) {
				case ObservationKind.WorldItem: {
					Item now_ = Main.item[obs.Index];
					SlotItem before = obs.Before[0];
					// Same item still there (stack reduced) or gone / slot reused by a new item.
					bool sameItem = now_.active && now_.type == before.Type && Vector2.Distance(now_.Center, obs.Position) < 160f;
					int removed = sameItem ? before.Stack - now_.stack : before.Stack;
					Credit(ledger, before, removed, inRange, obs, "recogido del suelo");
					break;
				}
				case ObservationKind.Chest: {
					Chest c = Main.chest[obs.Index];
					if (c == null)
						break;
					SlotItem before = obs.Before[0];
					SlotItem after = SlotItem.Of(c.item[obs.Slot]);

					// Withdrawal: credit, except units that came from this player's own unbacked deposit.
					int removed = before.IsAir ? 0 : after.SameItemAs(before) ? before.Stack - after.Stack : before.Stack;
					if (removed > 0) {
						ItemKey wKey = ItemKey.From(before.Type, before.Prefix, removed, out long wAmount);
						long tainted = ledger.TaintedWithdrawal(obs.Index, wKey, wAmount);
						if (wAmount - tainted > 0)
							Credit(ledger, before, (int)Math.Min(int.MaxValue, wKey.IsCoins ? removed : wAmount - tainted), inRange, obs, $"sacado del cofre #{obs.Index}");
					}

					// Deposit: must be backed by items that left the player's inventory (settled in Audit).
					int added = after.IsAir ? 0 : after.SameItemAs(before) ? after.Stack - before.Stack : after.Stack;
					if (added > 0) {
						ItemKey dKey = ItemKey.From(after.Type, after.Prefix, added, out long dAmount);
						ledger.AddDeposit(dKey, dAmount, obs.Index, obs.Slot, now);
					}
					break;
				}
				case ObservationKind.TileEntity: {
					if (!TileEntity.ByID.TryGetValue(obs.Index, out TileEntity te))
						break;
					SlotItem[] after = CaptureTileEntity(te);
					if (after == null || after.Length != obs.Before.Length)
						break;
					for (int i = 0; i < after.Length; i++)
						CreditDiff(ledger, obs.Before[i], after[i], inRange, obs, "sacado de maniquí/perchero");
					break;
				}
			}
		}

		void CreditDiff(PlayerLedger ledger, SlotItem before, SlotItem after, bool inRange, Observation obs, string reason)
		{
			int removed = before.IsAir ? 0 : after.SameItemAs(before) ? before.Stack - after.Stack : before.Stack;
			Credit(ledger, before, removed, inRange, obs, reason);
		}

		void Credit(PlayerLedger ledger, SlotItem before, int removed, bool inRange, Observation obs, string reason)
		{
			if (removed <= 0 || before.IsAir)
				return;
			ItemKey key = ItemKey.From(before.Type, before.Prefix, removed, out long amount);
			if (!inRange) {
				ViolationLog.Write("SOSPECHA", $"{ViolationLog.DescribePlayer(obs.Player)} tomó {key.Describe(amount)} a distancia " +
					$"{Vector2.Distance(Main.player[obs.Player].Center, obs.Position) / 16f:F0} tiles ({reason}); no se acredita");
				return;
			}
			ledger.AddCredit(key, amount, now, cfg.CreditLifetimeTicks, reason);
		}
	}

	// =================================================================== per tick ledger

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.Server)
			return;
		AntiCheatConfig cfg = Config;
		RunPendingSelfTest(cfg);
		if (!cfg.InventoryScannerEnabled) {
			lock (observationLock)
				observations.Clear();
			Array.Clear(ledgers);
			return;
		}

		ignoredTypes = cfg.IgnoredItems.Where(d => d != null && !d.IsUnloaded).Select(d => d.Type).ToHashSet();
		CountBobbers();
		ProcessObservations(cfg);

		for (int i = 0; i < Main.maxPlayers; i++) {
			Player p = Main.player[i];
			RemoteClient client = Netplay.Clients[i];
			if (p == null || !p.active || client == null || !client.IsActive || client.State != 10) {
				ledgers[i] = null;
				InventoryMirror.Reset(i);
				continue;
			}

			if (ledgers[i] == null || ledgers[i].Name != p.name)
				ledgers[i] = new PlayerLedger(p.name, WarmupTicks);

			try {
				Audit(i, p, ledgers[i], cfg);
			}
			catch (Exception e) {
				Mod.Logger.Error($"Anti-cheat audit failed for player {i}", e);
			}
		}
	}

	private void CountBobbers()
	{
		Array.Clear(bobbers);
		foreach (Projectile proj in Main.projectile)
			if (proj.active && proj.bobber && proj.owner >= 0 && proj.owner < Main.maxPlayers)
				bobbers[proj.owner]++;
	}

	private bool IsExempt(Player p, AntiCheatConfig cfg)
	{
		if (cfg.ExemptJourneyMode && (Main.GameMode == GameModeID.Creative || p.difficulty == PlayerDifficultyID.Creative))
			return true;
		return cfg.ExemptPlayerNames.Any(n => string.Equals(n?.Trim(), p.name, StringComparison.OrdinalIgnoreCase));
	}

	private void Audit(int whoAmI, Player p, PlayerLedger ledger, AntiCheatConfig cfg)
	{
		long now = Now;
		// Audit the player's real inventory as mirrored by the client half (see InventoryMirror), not the copy vanilla
		// syncs to the server, which a "double edit" can hide changes from. Until the mirror arrives, just wait.
		if (!InventoryMirror.Capture(whoAmI, ledger.CurrentTotals, ledger.CurrentSlots)) {
			// Never re-baseline on a mid-game resync (a cheater could force one to launder an edit): just pause.
			if (!ledger.HasBaseline)
				ledger.WarmupTicks = Math.Max(ledger.WarmupTicks, 1);
			return;
		}
		Dictionary<ItemKey, long> current = ledger.CurrentTotals;

		if (ledger.WarmupTicks > 0 || IsExempt(p, cfg)) {
			// Joining: the full inventory arrives in many packets. Just follow it.
			if (ledger.WarmupTicks > 0)
				ledger.WarmupTicks--;
			AcceptAll(ledger);
			return;
		}

		ledger.UpdateNpcChat(p, now);
		ledger.UpdateFishing(bobbers[whoAmI], now);
		ledger.SamplePosition(p, now, cfg.StationHistorySeconds * 60);
		ledger.Expire(now, cfg);

		// 1) Decreases are always legitimate; remember them (they pay for crafts, purchases, returns).
		foreach (var (key, confirmed) in ledger.Confirmed.ToList()) {
			long cur = current.GetValueOrDefault(key);
			if (cur >= confirmed)
				continue;
			ledger.RecordDecrease(key, confirmed - cur, now);
			SetConfirmed(ledger, key, cur);
		}

		// 1b) Chest deposits must be backed by what left the inventory; unbacked units go to quarantine.
		List<PlayerLedger.DepositClaim> unbacked = ledger.SettleDeposits(now, cfg);
		if (unbacked != null)
			foreach (PlayerLedger.DepositClaim claim in unbacked)
				QuarantineDeposit(whoAmI, p, ledger, claim);

		// 2) Increases must be justified.
		var stillPending = new HashSet<ItemKey>();
		foreach (var (key, cur) in current) {
			long confirmed = ledger.Confirmed.GetValueOrDefault(key);
			long increase = cur - confirmed;
			if (increase <= 0)
				continue;

			if (!key.IsCoins && ignoredTypes.Contains(key.Type)) {
				SetConfirmed(ledger, key, cur);
				continue;
			}

			why.Clear();
			long justified = ledger.Justify(p, key, increase, now, cfg, cfg.VerboseLog ? why : null);
			if (justified > 0) {
				SetConfirmed(ledger, key, confirmed + justified);
				if (cfg.VerboseLog)
					ViolationLog.Write("OK", $"{ViolationLog.DescribePlayer(whoAmI)} +{key.Describe(justified)} <- {string.Join(", ", why)}");
			}

			long unexplained = increase - justified;
			if (unexplained <= 0)
				continue;

			stillPending.Add(key);
			if (!ledger.PendingSince.TryGetValue(key, out long since))
				ledger.PendingSince[key] = since = now;
			if (now - since >= cfg.GraceTicks)
				HandleViolation(whoAmI, p, ledger, key, unexplained, cfg);
		}

		// 3) Resolve what is no longer pending.
		foreach (ItemKey key in ledger.PendingSince.Keys.ToList()) {
			if (stillPending.Contains(key))
				continue;
			ledger.PendingSince.Remove(key);
			if (ledger.Flags.Remove(key, out PlayerLedger.Flag flag))
				ViolationLog.Write("CORREGIDO", $"{ViolationLog.DescribePlayer(whoAmI)}: {key.Describe(flag.Amount)} ya no está en su inventario");
		}

		if (ledger.PendingSince.Count == 0)
			Array.Copy(ledger.CurrentSlots, ledger.CleanSlots, ledger.CleanSlots.Length);
	}

	private static void AcceptAll(PlayerLedger ledger)
	{
		ledger.HasBaseline = true;
		ledger.ClearDeposits();
		ledger.Confirmed.Clear();
		foreach (var (key, amount) in ledger.CurrentTotals)
			ledger.Confirmed[key] = amount;
		ledger.PendingSince.Clear();
		ledger.Flags.Clear();
		Array.Copy(ledger.CurrentSlots, ledger.CleanSlots, ledger.CleanSlots.Length);
	}

	private static void SetConfirmed(PlayerLedger ledger, ItemKey key, long amount)
	{
		if (amount <= 0)
			ledger.Confirmed.Remove(key);
		else
			ledger.Confirmed[key] = amount;
	}

	// =================================================================== violations

	private void HandleViolation(int whoAmI, Player p, PlayerLedger ledger, ItemKey key, long amount, AntiCheatConfig cfg)
	{
		long now = Now;
		string who = ViolationLog.DescribePlayer(whoAmI);
		ledger.Flags.TryGetValue(key, out PlayerLedger.Flag flag);

		if (!cfg.RevertIllegitimateItems) {
			ViolationLog.Write("DETECCION", $"{who}: aumento injustificado de {key.Describe(amount)} " +
				$"(antes {Format(key, ledger.Confirmed.GetValueOrDefault(key))}). Solo registro (reversión desactivada). {ledger.DescribeRecentActivity(now)}");
			ledger.ViolationTicks.Enqueue(now);
			SetConfirmed(ledger, key, ledger.Confirmed.GetValueOrDefault(key) + amount);
			ledger.PendingSince.Remove(key);
			testRun?.Violations.Add((key, amount, new List<ClientCorrection.Op>()));
			CheckKick(whoAmI, ledger, cfg, null);
			return;
		}

		if (flag != null && now - flag.LastSentTick < cfg.CorrectionTimeoutTicks)
			return; // waiting for the client to apply the last correction

		if (flag == null) {
			flag = new PlayerLedger.Flag();
			ledger.Flags[key] = flag;
			ledger.ViolationTicks.Enqueue(now);

			string slots = string.Join(", ", HintedSlots(ledger, key).Select(i => InventorySlots.Layout[i]).Select(s => $"{s.Container}[{s.Index}]"));
			ViolationLog.Write("DETECCION",
				$"{who}: aumento injustificado de {key.Describe(amount)}. " +
				$"Cantidad legítima {Format(key, ledger.Confirmed.GetValueOrDefault(key))}, actual {Format(key, ledger.CurrentTotals.GetValueOrDefault(key))}. " +
				$"Slots: {(slots.Length > 0 ? slots : "?")}. Pos ({p.Center.X / 16:F0},{p.Center.Y / 16:F0}). {ledger.DescribeRecentActivity(now)}. Acción: revertir.");

			if (testRun != null) {
				// self-test: no chat
			}
			else if (cfg.NotifyOffender)
				ChatHelper.SendChatMessageToClient(NetworkText.FromKey("Mods.EasyAntiCheatEngine.Messages.InventoryReverted", key.ChatTag(amount)), Color.OrangeRed, whoAmI);
			if (cfg.BroadcastDetections && testRun == null)
				ChatHelper.BroadcastChatMessage(NetworkText.FromKey("Mods.EasyAntiCheatEngine.Messages.DetectionBroadcast", p.name, key.ChatTag(amount)), Color.OrangeRed);
		}
		else {
			ViolationLog.Write("REINTENTO", $"{who} no aplicó la corrección de {key.Describe(amount)} (intento {flag.Attempts + 1}).");
		}

		flag.Attempts++;
		flag.Amount = amount;
		flag.LastSentTick = now;
		ledger.LockdownUntil = now + cfg.LockdownSeconds * 60L;
		List<ClientCorrection.Op> ops = BuildCorrection(ledger, key, amount);
		if (testRun != null) {
			testRun.Violations.Add((key, amount, ops));
			return; // self-test: no packet, no kick
		}
		ClientCorrection.Send(Mod, whoAmI, ops);

		CheckKick(whoAmI, ledger, cfg, flag);
	}

	/// <summary>Takes the unbacked part of a deposit back out of the chest (server-authoritative) and records it in quarantine.</summary>
	private void QuarantineDeposit(int whoAmI, Player p, PlayerLedger ledger, PlayerLedger.DepositClaim claim)
	{
		Chest chest = claim.Chest >= 0 && claim.Chest < Main.maxChests ? Main.chest[claim.Chest] : null;
		long removed = 0;
		if (chest != null) {
			// The slot it went into first, then any other slot holding the same item.
			IEnumerable<int> order = new[] { claim.Slot }.Concat(Enumerable.Range(0, chest.item.Length).Where(i => i != claim.Slot));
			foreach (int slot in order) {
				long left = claim.Remaining - removed;
				if (left <= 0)
					break;
				Item item = chest.item[slot];
				if (item == null || item.IsAir || ItemKey.From(item.type, item.prefix, 1, out long unit) != claim.Key)
					continue;
				long units = Math.Min(item.stack, left / unit); // coins: whole coins only
				if (units <= 0)
					continue;
				item.stack -= (int)units;
				if (item.stack <= 0)
					item.TurnToAir();
				removed += units * unit;
				if (testRun == null)
					NetMessage.SendData(MessageID.SyncChestItem, -1, -1, null, claim.Chest, slot);
			}
		}

		string where = chest != null ? $"cofre #{claim.Chest} en ({chest.x},{chest.y})" : $"cofre #{claim.Chest} (ya no existe)";
		Quarantine.Entry entry = removed > 0 ? Quarantine.Add(p.name, claim.Key, removed, chest?.x ?? 0, chest?.y ?? 0) : null;
		ledger.ViolationTicks.Enqueue(Now);
		testRun?.Violations.Add((claim.Key, claim.Remaining, new List<ClientCorrection.Op>()));
		ViolationLog.Write("DETECCION",
			$"{ViolationLog.DescribePlayer(whoAmI)}: depositó {claim.Key.Describe(claim.Amount)} en {where} sin que saliera de su inventario " +
			$"({claim.Key.Describe(claim.Remaining)} sin respaldo). Retirado del cofre: {Format(claim.Key, removed)}" +
			(entry != null ? $", en cuarentena #{entry.Id}." : "."));
		if (testRun == null && Config.NotifyOffender)
			ChatHelper.SendChatMessageToClient(NetworkText.FromKey("Mods.EasyAntiCheatEngine.Messages.DepositRemoved", claim.Key.ChatTag(claim.Remaining)), Color.OrangeRed, whoAmI);
		CheckKick(whoAmI, ledger, Config, null);
	}

	private static string Format(ItemKey key, long amount) => key.IsCoins ? ItemKey.FormatCoins(amount) : amount.ToString();

	private void CheckKick(int whoAmI, PlayerLedger ledger, AntiCheatConfig cfg, PlayerLedger.Flag flag)
	{
		if (testRun != null)
			return; // never kick the self-test's simulated player
		string reason = null; // log text (server log stays in Spanish)
		NetworkText kickText = null; // shown to the player, in their language
		if (cfg.KickAfterIgnoredCorrections > 0 && flag != null && flag.Attempts > cfg.KickAfterIgnoredCorrections) {
			reason = "ignoró las correcciones del anti-cheat";
			kickText = NetworkText.FromKey("Mods.EasyAntiCheatEngine.Kick.IgnoredCorrections");
		}
		else if (cfg.KickAfterViolations > 0 && ledger.ViolationsInWindow(Now, cfg.ViolationWindowMinutes * 3600L) >= cfg.KickAfterViolations) {
			reason = $"{cfg.KickAfterViolations} detecciones en {cfg.ViolationWindowMinutes} min";
			kickText = NetworkText.FromKey("Mods.EasyAntiCheatEngine.Kick.TooManyViolations", cfg.KickAfterViolations, cfg.ViolationWindowMinutes);
		}
		if (reason == null)
			return;

		ViolationLog.Write("EXPULSION", $"{ViolationLog.DescribePlayer(whoAmI)} expulsado: {reason}");
		NetMessage.BootPlayer(whoAmI, kickText);
		ledgers[whoAmI] = null;
	}

	/// <summary>Slots holding <paramref name="key"/> that gained items since the last clean snapshot.</summary>
	private static IEnumerable<int> HintedSlots(PlayerLedger ledger, ItemKey key)
	{
		int found = 0;
		for (int i = 0; i < ledger.CurrentSlots.Length && found < MaxHintedSlots; i++) {
			SlotItem cur = ledger.CurrentSlots[i];
			if (cur.IsAir || ItemKey.From(cur.Type, cur.Prefix, 1, out _) != key)
				continue;
			SlotItem clean = ledger.CleanSlots[i];
			if (!clean.SameItemAs(cur) || cur.Stack > clean.Stack) {
				found++;
				yield return i;
			}
		}
	}

	/// <summary>
	/// "Return the item to its previous amount": every slot that gained the item goes back to what it held
	/// before (which also undoes type/prefix swaps); anything left is removed wherever it is.
	/// If a restored item turns out to be a duplicate, the ledger flags it in turn, so this self-heals.
	/// </summary>
	private static List<ClientCorrection.Op> BuildCorrection(PlayerLedger ledger, ItemKey key, long amount)
	{
		var ops = new List<ClientCorrection.Op>();
		long left = amount;

		if (!key.IsCoins) {
			foreach (int i in HintedSlots(ledger, key)) {
				if (left <= 0)
					break;
				SlotItem cur = ledger.CurrentSlots[i];
				SlotItem clean = ledger.CleanSlots[i];
				int gained = clean.SameItemAs(cur) ? cur.Stack - clean.Stack : cur.Stack;
				int take = (int)Math.Min(gained, left);
				SlotItem target = take == cur.Stack && !clean.SameItemAs(cur)
					? clean // whole slot is illegitimate: put back whatever was there
					: cur with { Stack = cur.Stack - take };
				ops.Add(new ClientCorrection.Op(ClientCorrection.OpKind.SetSlot, InventorySlots.Layout[i], cur.Type, cur.Prefix, target, take));
				left -= take;
			}
		}

		if (left > 0)
			ops.Add(new ClientCorrection.Op(ClientCorrection.OpKind.Remove, default, key.Type, key.Prefix, default, left));
		return ops;
	}
}

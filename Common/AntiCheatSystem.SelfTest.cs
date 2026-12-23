using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EasyAntiCheatEngine.Common.Compat;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// "anticheat selftest" (server console). Runs the real ledger code, with the real recipes, items and NPCs of
/// this server, against a simulated player placed in a free player slot high in the sky.
///
/// Everything runs synchronously inside one server tick with a fake clock, so the simulated player never
/// takes part in a real game update. Temporary world changes (a workbench tile, a chest object, an NPC, world
/// items) are undone before the tick ends. Detections are captured instead of being logged, sent or punished.
///
/// What it cannot test: the client half (applying a correction, the Cheat Engine scanner), which needs a real client.
/// </summary>
public sealed partial class AntiCheatSystem
{
	private sealed class SelfTestRun
	{
		public readonly List<(ItemKey key, long amount, List<ClientCorrection.Op> ops)> Violations = new();
		public readonly List<string> Failures = new();
		public readonly List<string> Results = new();
	}

	private static long? testClock;
	private SelfTestRun testRun;
	private CommandCaller pendingSelfTest;

	// state of the scenario being run
	private int tSlot;
	private Player tPlayer;
	private PlayerLedger tLedger;
	private AntiCheatConfig tCfg;
	private Vector2 tOrigin;
	private string tName;

	/// <summary>Called by the console command; the test runs on the main thread at the next update.</summary>
	public void RequestSelfTest(CommandCaller caller)
	{
		pendingSelfTest = caller;
		caller.Reply("Autoprueba programada para el próximo tick...");
	}

	private void RunPendingSelfTest(AntiCheatConfig cfg)
	{
		CommandCaller caller = pendingSelfTest;
		if (caller == null)
			return;
		pendingSelfTest = null;

		if (cfg.ExemptJourneyMode && Main.GameMode == GameModeID.Creative) {
			caller.Reply("No se puede: el mundo está en modo Viaje y ExemptJourneyMode está activado (todo se acepta).", Color.Red);
			return;
		}

		tSlot = -1;
		for (int i = Main.maxPlayers - 1; i >= 0; i--) {
			if (!Main.player[i].active && (Netplay.Clients[i] == null || !Netplay.Clients[i].IsActive)) {
				tSlot = i;
				break;
			}
		}
		if (tSlot < 0) {
			caller.Reply("No hay un slot de jugador libre para el jugador simulado.", Color.Red);
			return;
		}
		if (!TryFindEmptySky(out tOrigin)) {
			caller.Reply("No encontré una zona vacía en el cielo para la prueba.", Color.Red);
			return;
		}

		Player original = Main.player[tSlot];
		PlayerLedger originalLedger = ledgers[tSlot];
		var run = new SelfTestRun();
		testRun = run;
		tCfg = cfg;
		ViolationLog.Capture = new List<string>();
		Quarantine.BeginTest();

		try {
			RunScenarios(run);
		}
		catch (Exception e) {
			run.Failures.Add($"La autoprueba se interrumpió: {e.GetType().Name}: {e.Message}");
			Mod.Logger.Error("Self-test crashed", e);
		}
		finally {
			Main.player[tSlot] = original;
			ledgers[tSlot] = originalLedger;
			testRun = null;
			testClock = null;
			ViolationLog.Capture = null;
			Quarantine.EndTest();
			lock (observationLock)
				observations.RemoveAll(o => o.Player == tSlot);
			bobbers[tSlot] = 0;
			InventoryMirror.Reset(tSlot);
		}

		foreach (string line in run.Results)
			caller.Reply(line, line.StartsWith("[OK]") ? Color.LightGreen : line.StartsWith("[--]") ? Color.Gray : Color.OrangeRed);
		int passed = run.Results.Count(r => r.StartsWith("[OK]"));
		int failed = run.Results.Count(r => r.StartsWith("[FALLA]"));
		int skipped = run.Results.Count(r => r.StartsWith("[--]"));
		string summary = $"Autoprueba: {passed} OK, {failed} fallas, {skipped} omitidas.";
		caller.Reply(summary, failed == 0 ? Color.LightGreen : Color.OrangeRed);
		ViolationLog.Write("SELFTEST", summary + (failed > 0 ? " Fallas: " + string.Join(" | ", run.Results.Where(r => r.StartsWith("[FALLA]"))) : ""));
	}

	// =================================================================== scenarios

	private void RunScenarios(SelfTestRun run)
	{
		int grace = tCfg.GraceTicks + 2;

		Scenario(run, "Edición de stack (Cheat Engine) se detecta y se revierte", () => {
			Give(0, ItemID.DirtBlock, 10);
			Begin();
			tPlayer.inventory[0].stack = 999;
			Step(grace);
			var v = ExpectViolation(ItemID.DirtBlock, 989);
			if (v != null) {
				var op = v.Value.ops.FirstOrDefault();
				Expect(op.Kind == ClientCorrection.OpKind.SetSlot && op.NewItem.Stack == 10, $"la corrección debería dejar el slot en 10 (fue {op.Kind} → {op.NewItem.Stack})");
			}
			tPlayer.inventory[0].stack = 10; // what the client does when it applies the correction
			Step(2);
			Expect(!tLedger.Flags.Any(), "tras aplicar la corrección la detección debería resolverse");
			Expect(ViolationLog.Capture.Any(l => l.Contains("[CORREGIDO]")), "debería registrarse CORREGIDO");
		});

		Scenario(run, "Cambio de tipo de item se revierte al item original", () => {
			Give(0, ItemID.DirtBlock, 50);
			Begin();
			tPlayer.inventory[0] = new Item(ItemID.Zenith);
			Step(grace);
			var v = ExpectViolation(ItemID.Zenith, 1);
			if (v != null) {
				var op = v.Value.ops.FirstOrDefault();
				Expect(op.NewItem.Type == ItemID.DirtBlock && op.NewItem.Stack == 50, "la corrección debería devolver los 50 bloques de tierra");
			}
			tPlayer.inventory[0] = new Item(ItemID.DirtBlock, 50);
			Step(2);
			Expect(Violations().Count == 1, "devolver el item original no debería ser una nueva detección");
		});

		Scenario(run, "Edición de monedas se detecta", () => {
			Give(50, ItemID.GoldCoin, 5);
			Begin();
			tPlayer.inventory[50] = new Item(ItemID.PlatinumCoin, 999);
			Step(grace);
			Expect(Violations().Any(v => v.key.IsCoins), "debería detectar el aumento de monedas");
		});

		Scenario(run, "Mover items entre inventario, alcancía y basura no es trampa", () => {
			Give(0, ItemID.IronBar, 20);
			Give(1, ItemID.Wood, 30);
			Begin();
			tPlayer.bank.item[0] = tPlayer.inventory[0];
			tPlayer.inventory[0] = new Item();
			Step(3);
			tPlayer.trashItem = tPlayer.inventory[1];
			tPlayer.inventory[1] = new Item();
			Step(3);
			tPlayer.inventory[5] = tPlayer.trashItem;
			tPlayer.trashItem = new Item();
			Step(grace);
			ExpectNoViolation();
		});

		Scenario(run, "Recoger un item del suelo se acepta", () => {
			Begin();
			int idx = SpawnWorldItem(tPlayer.Center, ItemID.Gel, 25);
			try {
				ObserveWorldItem(tSlot, idx); // the pickup packet
				Main.item[idx].active = false; // vanilla applies it
				Give(0, ItemID.Gel, 25);
				Step(grace);
				ExpectNoViolation();
			}
			finally {
				Main.item[idx].active = false;
			}
		});

		Scenario(run, "Recoger un item a distancia imposible no se acredita", () => {
			Begin();
			Vector2 far = tPlayer.Center + new Vector2((tCfg.PickupRangeTiles + 20) * 16, 0);
			int idx = SpawnWorldItem(far, ItemID.Gel, 25);
			try {
				ObserveWorldItem(tSlot, idx);
				Main.item[idx].active = false;
				Give(0, ItemID.Gel, 25);
				Step(grace);
				ExpectViolation(ItemID.Gel, 25);
				Expect(ViolationLog.Capture.Any(l => l.Contains("[SOSPECHA]")), "debería registrarse SOSPECHA");
			}
			finally {
				Main.item[idx].active = false;
			}
		});

		Scenario(run, "Sacar items de un cofre se acepta", () => {
			Begin();
			int chest = Array.FindIndex(Main.chest, c => c == null);
			if (chest < 0) {
				Skip("no hay índices de cofre libres");
				return;
			}
			var c = new Chest { x = (int)(tPlayer.Center.X / 16), y = (int)(tPlayer.Center.Y / 16) };
			for (int i = 0; i < c.item.Length; i++)
				c.item[i] ??= new Item();
			c.item[0] = new Item(ItemID.Diamond, 7);
			Main.chest[chest] = c;
			try {
				ObserveChest(tSlot, chest, 0);
				c.item[0] = new Item();
				Give(0, ItemID.Diamond, 7);
				Step(grace);
				ExpectNoViolation();
			}
			finally {
				Main.chest[chest] = null;
			}
		});

		Scenario(run, "Depositar en un cofre lo que tenías se acepta", () => {
			Give(0, ItemID.StoneBlock, 50);
			Begin();
			WithTempChest(c => {
				ObserveChest(tSlot, ChestIndex(c), 0);
				c.item[0] = new Item(ItemID.StoneBlock, 50);
				tPlayer.inventory[0] = new Item();
				Step(tCfg.DepositGraceTicks + 5);
				Expect(c.item[0].stack == 50, $"el cofre debería conservar 50 (tiene {c.item[0].stack})");
				ExpectNoViolation();
			});
		});

		Scenario(run, "Depositar en un cofre lo que no tenías se retira a cuarentena", () => {
			Give(0, ItemID.StoneBlock, 12);
			Begin();
			int before = Quarantine.Pending.Count();
			WithTempChest(c => {
				ObserveChest(tSlot, ChestIndex(c), 0);
				c.item[0] = new Item(ItemID.StoneBlock, 3000); // double edit: the server only knew about 12
				tPlayer.inventory[0] = new Item();
				Step(tCfg.DepositGraceTicks + 5);
				Expect(c.item[0].stack == 12, $"el cofre debería quedar con las 12 legítimas (tiene {c.item[0].stack})");
				var q = Quarantine.Pending.Skip(before).FirstOrDefault();
				Expect(q != null && q.Amount == 2988, $"deberían quedar 2988 en cuarentena (hay {q?.Amount ?? 0})");
			});
		});

		Scenario(run, "Sacar de inmediato un depósito sin respaldo no lo legitima", () => {
			Give(0, ItemID.StoneBlock, 12);
			Begin();
			WithTempChest(c => {
				ObserveChest(tSlot, ChestIndex(c), 0);
				c.item[0] = new Item(ItemID.StoneBlock, 3000);
				tPlayer.inventory[0] = new Item();
				Step(2);
				ObserveChest(tSlot, ChestIndex(c), 0); // takes it right back out, before the grace period ends
				c.item[0] = new Item();
				Give(0, ItemID.StoneBlock, 3000);
				Step(tCfg.GraceTicks + tCfg.DepositGraceTicks + 5);
				ExpectViolation(ItemID.StoneBlock, 2988);
			});
		});

		Scenario(run, "Fabricar a mano (antorchas) se acepta", () => {
			Give(0, ItemID.Wood, 5);
			Give(1, ItemID.Gel, 5);
			Begin();
			tPlayer.inventory[0].stack -= 1;
			tPlayer.inventory[1].stack -= 1;
			Give(2, ItemID.Torch, 3);
			Step(grace);
			ExpectNoViolation();
		});

		Scenario(run, "Fabricar con la estación al lado se acepta", () => {
			Give(0, ItemID.Wood, 20);
			Begin();
			WithTile(TileID.WorkBenches, () => {
				tPlayer.inventory[0].stack -= 8;
				Give(1, ItemID.WoodenTable, 1);
				Step(grace);
			});
			ExpectNoViolation();
		});

		Scenario(run, "Fabricar sin la estación se rechaza", () => {
			if (!tCfg.RequireCraftingStation) {
				Skip("RequireCraftingStation está desactivado");
				return;
			}
			Give(0, ItemID.Wood, 20);
			Begin();
			tPlayer.inventory[0].stack -= 8;
			Give(1, ItemID.WoodenTable, 1);
			Step(grace);
			ExpectViolation(ItemID.WoodenTable, 1);
			Expect(tLedger.LastCraftRejection != null, "debería quedar el motivo 'sin estación cercana'");
		});

		Scenario(run, "Fabricar sin gastar ingredientes se rechaza", () => {
			Give(0, ItemID.Wood, 20);
			Begin();
			WithTile(TileID.WorkBenches, () => {
				Give(1, ItemID.WoodenTable, 1);
				Step(grace);
			});
			ExpectViolation(ItemID.WoodenTable, 1);
		});

		Scenario(run, "Comprar a un NPC pagando se acepta; sin pagar se rechaza", () => {
			long price = RecipeIndex.Value(new ItemKey(ItemID.Torch, 0)) * 10;
			Give(50, ItemID.GoldCoin, 50);
			Begin();
			WithNpc(NPCID.Merchant, () => {
				RemoveCoins(price);
				Give(1, ItemID.Torch, 10);
				Step(grace);
				ExpectNoViolation();
				Give(2, ItemID.Torch, 10); // second batch, no payment
				Step(grace);
				ExpectViolation(ItemID.Torch, 10);
			});
		});

		Scenario(run, "Vender a un NPC se acepta; monedas sin vender se rechazan", () => {
			long sell = RecipeIndex.Value(new ItemKey(ItemID.Diamond, 0)) / 5 * 5;
			Give(0, ItemID.Diamond, 5);
			Begin();
			WithNpc(NPCID.Merchant, () => {
				tPlayer.inventory[0] = new Item();
				AddCoins(sell);
				Step(grace);
				ExpectNoViolation();
				AddCoins(1_000_000);
				Step(grace);
				Expect(Violations().Any(v => v.key.IsCoins), "1 platino sin vender nada debería detectarse");
			});
		});

		Scenario(run, "Pescar se acepta; sin corcho se rechaza", () => {
			Begin();
			bobbers[tSlot] = 1;
			Step(2);
			bobbers[tSlot] = 0; // line reeled in
			Give(0, ItemID.Bass, 1);
			Step(grace);
			ExpectNoViolation();
			Step(150); // fishing window expires
			Give(1, ItemID.Bass, 1);
			Step(grace);
			ExpectViolation(ItemID.Bass, 1);
		});

		Scenario(run, "Bloqueo tras una detección impide guardar en cofres", () => {
			Give(0, ItemID.DirtBlock, 10);
			Begin();
			tPlayer.inventory[0].stack = 999;
			Step(grace);
			ExpectViolation(ItemID.DirtBlock, 989);
			var ms = new MemoryStream();
			var w = new BinaryWriter(ms);
			w.Write((short)0); // chest
			w.Write((byte)0);  // slot
			w.Write((short)999);
			w.Flush();
			ms.Position = 0;
			var reader = new BinaryReader(ms);
			byte msg = MsgSyncChestItem;
			bool blocked = HijackGetData(ref msg, ref reader, tSlot);
			if (!tCfg.InventoryScannerEnabled || tCfg.LockdownSeconds == 0)
				Skip("escáner de inventario o bloqueo desactivados");
			else
				Expect(blocked, "el paquete de cofre debería bloquearse durante el bloqueo");
		});

		Scenario(run, "Retirar de Magic Storage se acepta (enganche real)", () => {
			if (!ModLoader.HasMod("MagicStorage")) {
				Skip("Magic Storage no está cargado");
				return;
			}
			Expect(MagicStorageCompat.HookedCount == 5, $"deberían estar los 5 enganches activos (hay {MagicStorageCompat.HookedCount})");
			Begin();
			MagicStorageCompat.InvokeWithdrawForTest(tPlayer, new Item(ItemID.Diamond, 12));
			Give(0, ItemID.Diamond, 12);
			Step(grace);
			ExpectNoViolation();
		});

		Scenario(run, "Slots de accesorios de mods se cuentan", () => {
			Item[] modded = InventorySlots.Array(tPlayer, Container.ModAccessory);
			if (modded == null || modded.Length == 0) {
				Skip("ningún mod agrega slots de accesorios");
				return;
			}
			Give(0, ItemID.HermesBoots, 1);
			Begin();
			modded[0] = tPlayer.inventory[0];
			tPlayer.inventory[0] = new Item();
			Step(tCfg.ReturnWindowTicks + 30); // longer than the return window
			tPlayer.inventory[0] = modded[0];
			modded[0] = new Item();
			Step(grace);
			ExpectNoViolation();
		});
	}

	// =================================================================== helpers

	private void Scenario(SelfTestRun run, string name, Action body)
	{
		tName = name;
		int failuresBefore = run.Failures.Count;
		int resultsBefore = run.Results.Count;

		var p = new Player { name = "AntiCheatSelfTest", whoAmI = tSlot, active = true };
		p.position = tOrigin;
		p.inventory = Enumerable.Range(0, p.inventory.Length).Select(_ => new Item()).ToArray();
		Main.player[tSlot] = p;
		tPlayer = p;
		tLedger = new PlayerLedger(p.name, 1);
		ledgers[tSlot] = tLedger;
		testClock = 1_000_000;
		bobbers[tSlot] = 0;
		testRun.Violations.Clear();
		ViolationLog.Capture.Clear();
		lock (observationLock)
			observations.RemoveAll(o => o.Player == tSlot);

		try {
			body();
		}
		catch (Exception e) {
			run.Failures.Add($"excepción {e.GetType().Name}: {e.Message}");
		}

		if (run.Results.Count > resultsBefore)
			return; // skipped
		var newFailures = run.Failures.Skip(failuresBefore).ToList();
		run.Results.Add(newFailures.Count == 0 ? $"[OK] {name}" : $"[FALLA] {name}: {string.Join("; ", newFailures)}");
	}

	private void Skip(string why) => testRun.Results.Add($"[--] {tName} (omitida: {why})");

	private void Expect(bool condition, string message)
	{
		if (!condition)
			testRun.Failures.Add(message);
	}

	private List<(ItemKey key, long amount, List<ClientCorrection.Op> ops)> Violations() => testRun.Violations;

	private (ItemKey key, long amount, List<ClientCorrection.Op> ops)? ExpectViolation(int type, long amount)
	{
		var v = testRun.Violations.FirstOrDefault(x => x.key.Type == type);
		if (v.ops == null) {
			Expect(false, $"debería detectar {Lang.GetItemNameValue(type)} x{amount} y no lo detectó");
			return null;
		}
		Expect(v.amount == amount, $"detectó {v.amount} de {Lang.GetItemNameValue(type)}, esperaba {amount}");
		return v;
	}

	private void ExpectNoViolation()
	{
		foreach (var v in testRun.Violations)
			Expect(false, $"falso positivo: {v.key.Describe(v.amount)} ({tLedger.DescribeRecentActivity(Now)})");
	}

	private void Give(int slot, int type, int stack) => tPlayer.inventory[slot] = new Item(type, stack);

	/// <summary>Establishes the starting inventory as legitimate (like a player joining).</summary>
	private void Begin() => Step(1);

	private void Step(int ticks)
	{
		for (int i = 0; i < ticks; i++) {
			testClock++;
			tPlayer.position = tOrigin; // keep the simulated player still
			InventoryMirror.SetFromPlayer(tSlot, tPlayer); // what the client half would report
			ProcessObservations(tCfg);
			Audit(tSlot, tPlayer, tLedger, tCfg);
		}
	}

	private int SpawnWorldItem(Vector2 where, int type, int stack)
	{
		int idx = Item.NewItem(new EntitySource_Misc("AntiCheatSelfTest"), (int)where.X, (int)where.Y, 1, 1, type, stack, noBroadcast: true);
		Main.item[idx].Center = where;
		return idx;
	}

	private void RemoveCoins(long copper)
	{
		long total = tLedger.CurrentTotals.GetValueOrDefault(ItemKey.Coins) - copper;
		SetCoins(total);
	}

	private void AddCoins(long copper)
	{
		long total = tLedger.CurrentTotals.GetValueOrDefault(ItemKey.Coins) + copper;
		SetCoins(total);
	}

	/// <summary>Rewrites the four coin slots (50-53) to hold exactly <paramref name="copper"/>.</summary>
	private void SetCoins(long copper)
	{
		int[] types = { ItemID.PlatinumCoin, ItemID.GoldCoin, ItemID.SilverCoin, ItemID.CopperCoin };
		for (int i = 0; i < 4; i++) {
			long unit = ItemKey.CoinValue(types[i]);
			long n = copper / unit;
			copper -= n * unit;
			tPlayer.inventory[50 + i] = n > 0 ? new Item(types[i], (int)n) : new Item();
		}
	}

	private static int ChestIndex(Chest c) => Array.IndexOf(Main.chest, c);

	/// <summary>Temporarily registers an (empty) chest object next to the simulated player.</summary>
	private void WithTempChest(Action<Chest> body)
	{
		int index = Array.FindIndex(Main.chest, c => c == null);
		if (index < 0) {
			Skip("no hay índices de cofre libres");
			return;
		}
		var chest = new Chest { x = (int)(tPlayer.Center.X / 16), y = (int)(tPlayer.Center.Y / 16) };
		for (int i = 0; i < chest.item.Length; i++)
			chest.item[i] ??= new Item();
		Main.chest[index] = chest;
		try {
			body(chest);
		}
		finally {
			Main.chest[index] = null;
		}
	}

	/// <summary>Temporarily puts a tile next to the simulated player's feet (empty sky, restored afterwards).</summary>
	private void WithTile(int tileType, Action body)
	{
		int x = (int)(tOrigin.X / 16) + 2;
		int y = (int)((tOrigin.Y + tPlayer.height) / 16) - 1;
		Tile tile = Main.tile[x, y];
		bool hadTile = tile.HasTile;
		ushort oldType = tile.TileType;
		tile.HasTile = true;
		tile.TileType = (ushort)tileType;
		try {
			body();
		}
		finally {
			tile = Main.tile[x, y];
			tile.HasTile = hadTile;
			tile.TileType = oldType;
		}
	}

	/// <summary>Temporarily spawns an NPC (not broadcast) and makes the simulated player talk to it.</summary>
	private void WithNpc(int npcType, Action body)
	{
		int idx = NPC.NewNPC(new EntitySource_Misc("AntiCheatSelfTest"), (int)tPlayer.Center.X, (int)tPlayer.Center.Y, npcType);
		if (idx < 0 || idx >= Main.maxNPCs) {
			Skip("no se pudo crear el NPC");
			return;
		}
		try {
			tPlayer.SetTalkNPC(idx);
			body();
		}
		finally {
			tPlayer.SetTalkNPC(-1);
			Main.npc[idx].active = false;
			NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, idx);
		}
	}

	/// <summary>A spot high in the sky with no tiles around, so nothing in the world interferes.</summary>
	private static bool TryFindEmptySky(out Vector2 origin)
	{
		int y = Math.Max(60, (int)(Main.worldSurface * 0.3));
		for (int x = Main.spawnTileX; x < Main.maxTilesX - 60; x += 25) {
			bool empty = true;
			for (int i = x - 15; i <= x + 15 && empty; i++)
				for (int j = y - 10; j <= y + 10 && empty; j++)
					if (Main.tile[i, j].HasTile)
						empty = false;
			if (empty) {
				origin = new Vector2(x * 16, y * 16);
				return true;
			}
		}
		origin = default;
		return false;
	}
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common.Compat;

/// <summary>
/// Magic Storage integration (server side).
///
/// In multiplayer, Magic Storage removes the item from the storage on the server and sends it to the client,
/// which puts it straight into the inventory (no world item). Without this, every withdrawal would look like
/// a memory edit, the anti-cheat would remove the item, and since Magic Storage already took it out of the
/// storage the item would be lost.
///
/// How Magic Storage hands items to players (checked against its 1.4.4 source):
/// <list type="bullet">
/// <item>Withdraw from storage: server calls AuditSystem.ReportItemWithdraw(player, heart, item) with the exact
///       item sent to the client. Hooked here -> credit.</item>
/// <item>Withdraw a crafting station from a Crafting Access: not audited. Hooked TECraftingAccess.processClientOperations
///       and diffed its station list -> credit.</item>
/// <item>Crafting through the storage and removing a storage core: the result is dropped in the world
///       (QuickSpawnItem) -> already credited as a world pickup.</item>
/// <item>Deposit leftovers sent back to the client: the item just left the inventory -> already accepted as a return.</item>
/// </list>
/// Everything is reflection-based, so this mod does not need Magic Storage to build or run.
/// </summary>
public sealed class MagicStorageCompat : ModSystem
{
	private delegate void WithdrawOneOrig(Player player, object heart, Item item);
	private delegate void WithdrawManyOrig(Player player, object heart, Item[] items);
	private delegate void StationOpsOrig(object self);
	private delegate void WithdrawOneByIdOrig(int player, object heart, Item item);
	private delegate void WithdrawManyByIdOrig(int player, object heart, Item[] items);

	// The int overloads forward to the Player overloads. Both are hooked (in case the JIT inlines one into
	// the other); this flag stops the same withdrawal from being credited twice.
	[ThreadStatic]
	private static bool crediting;

	private static FieldInfo stationQueueField, stationsField;
	private static MethodInfo withdrawOneTarget;

	/// <summary>How many hooks were installed (5 when the integration is complete). Used by the self-test.</summary>
	public static int HookedCount { get; private set; }
	private static Type craftingAccessType;
	private static int portableCraftingAccessType = -1;
	private static bool portableResolved;

	public override bool IsLoadingEnabled(Mod mod) => ModLoader.HasMod("MagicStorage");

	public override void Load()
	{
		if (!ModLoader.TryGetMod("MagicStorage", out Mod magicStorage))
			return;

		Assembly asm = magicStorage.Code;
		Type audit = asm.GetType("MagicStorage.Common.Systems.Auditing.AuditSystem");
		Type heart = asm.GetType("MagicStorage.Components.TEStorageHeart");
		Type craftingAccess = asm.GetType("MagicStorage.Components.TECraftingAccess");

		if (audit != null && heart != null) {
			const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
			withdrawOneTarget = audit.GetMethod("ReportItemWithdraw", flags, null, new[] { typeof(Player), heart, typeof(Item) }, null);
			TryHook("AuditSystem.ReportItemWithdraw(Player, TEStorageHeart, Item)",
				withdrawOneTarget,
				new Action<WithdrawOneOrig, Player, object, Item>(OnWithdrawOne));
			TryHook("AuditSystem.ReportItemWithdraw(Player, TEStorageHeart, Item[])",
				audit.GetMethod("ReportItemWithdraw", flags, null, new[] { typeof(Player), heart, typeof(Item[]) }, null),
				new Action<WithdrawManyOrig, Player, object, Item[]>(OnWithdrawMany));
			TryHook("AuditSystem.ReportItemWithdraw(int, TEStorageHeart, Item)",
				audit.GetMethod("ReportItemWithdraw", flags, null, new[] { typeof(int), heart, typeof(Item) }, null),
				new Action<WithdrawOneByIdOrig, int, object, Item>(OnWithdrawOneById));
			TryHook("AuditSystem.ReportItemWithdraw(int, TEStorageHeart, Item[])",
				audit.GetMethod("ReportItemWithdraw", flags, null, new[] { typeof(int), heart, typeof(Item[]) }, null),
				new Action<WithdrawManyByIdOrig, int, object, Item[]>(OnWithdrawManyById));
		}
		else {
			Warn("AuditSystem / TEStorageHeart not found");
		}

		if (craftingAccess != null) {
			const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
			craftingAccessType = craftingAccess;
			stationQueueField = craftingAccess.GetField("clientOpQ", instance);
			stationsField = craftingAccess.GetField("stations", instance);
			if (stationQueueField != null && stationsField != null) {
				TryHook("TECraftingAccess.processClientOperations",
					craftingAccess.GetMethod("processClientOperations", instance, null, Type.EmptyTypes, null),
					new Action<StationOpsOrig, object>(OnStationOperations));
			}
			else {
				Warn("TECraftingAccess fields not found");
			}
		}
	}

	public override void Unload()
	{
		stationQueueField = null;
		stationsField = null;
		withdrawOneTarget = null;
		HookedCount = 0;
		craftingAccessType = null;
		portableCraftingAccessType = -1;
		portableResolved = false;
	}

	/// <summary>
	/// Self-test: calls Magic Storage's real (hooked) withdraw report. Our hook credits the item before running
	/// the original, which then fails harmlessly on the null storage heart; that failure is swallowed.
	/// </summary>
	public static void InvokeWithdrawForTest(Player player, Item item)
	{
		if (withdrawOneTarget == null)
			return;
		try {
			withdrawOneTarget.Invoke(null, new object[] { player, null, item });
		}
		catch {
			// expected: no real storage heart
		}
	}

	// ---------------------------------------------------------------- crafting station check support
	// Static and null-safe: StationCheck calls these whether or not Magic Storage is loaded.

	/// <summary>Item type of Magic Storage's Portable Crafting Access (crafts anywhere), or -1.</summary>
	public static int PortableCraftingAccessType {
		get {
			if (!portableResolved) {
				portableResolved = true;
				if (ModContent.TryFind("MagicStorage/PortableCraftingAccess", out ModItem item))
					portableCraftingAccessType = item.Type;
			}
			return portableCraftingAccessType;
		}
	}

	/// <summary>Adds the stations stored in every Crafting Access within <paramref name="range"/> pixels.</summary>
	public static void AddNearbyStationTiles(Vector2 center, float range, HashSet<int> tiles)
	{
		if (craftingAccessType == null || stationsField == null)
			return;
		foreach (TileEntity te in TileEntity.ByID.Values) {
			if (!craftingAccessType.IsInstanceOfType(te))
				continue;
			var tePos = new Vector2(te.Position.X * 16 + 16, te.Position.Y * 16 + 16);
			if (Vector2.Distance(tePos, center) > range)
				continue;
			if (stationsField.GetValue(te) is List<Item> stations)
				foreach (Item station in stations)
					if (station != null && !station.IsAir)
						StationCheck.AddWithEquivalents(station.createTile, tiles);
		}
	}

	private void TryHook(string name, MethodInfo target, Delegate hook)
	{
		if (target == null) {
			Warn($"{name} not found");
			return;
		}
		try {
			MonoModHooks.Add(target, hook);
			HookedCount++;
			Mod.Logger.Info($"Magic Storage integration: hooked {name}");
		}
		catch (Exception e) {
			Warn($"could not hook {name}: {e.Message}");
		}
	}

	private void Warn(string what) =>
		Mod.Logger.Warn($"Magic Storage integration incomplete ({what}). Withdrawals may be flagged as cheating; " +
			"update Anti Cheat Engine or add the affected items to IgnoredItems.");

	private static void OnWithdrawOne(WithdrawOneOrig orig, Player player, object heart, Item item)
	{
		bool outer = CreditAll(player?.whoAmI ?? -1, item == null ? null : new[] { item });
		try {
			orig(player, heart, item);
		}
		finally {
			if (outer)
				crediting = false;
		}
	}

	private static void OnWithdrawMany(WithdrawManyOrig orig, Player player, object heart, Item[] items)
	{
		bool outer = CreditAll(player?.whoAmI ?? -1, items);
		try {
			orig(player, heart, items);
		}
		finally {
			if (outer)
				crediting = false;
		}
	}

	private static void OnWithdrawOneById(WithdrawOneByIdOrig orig, int player, object heart, Item item)
	{
		bool outer = CreditAll(player, item == null ? null : new[] { item });
		try {
			orig(player, heart, item);
		}
		finally {
			if (outer)
				crediting = false;
		}
	}

	private static void OnWithdrawManyById(WithdrawManyByIdOrig orig, int player, object heart, Item[] items)
	{
		bool outer = CreditAll(player, items);
		try {
			orig(player, heart, items);
		}
		finally {
			if (outer)
				crediting = false;
		}
	}

	/// <summary>Credits the items unless an outer hook already did. Returns true if this call set the guard flag.</summary>
	private static bool CreditAll(int player, Item[] items)
	{
		if (crediting || Main.netMode != NetmodeID.Server || items == null)
			return false;
		crediting = true;
		foreach (Item item in items)
			if (item != null && !item.IsAir)
				ModContent.GetInstance<AntiCheatSystem>().GrantCredit(player, item.type, item.prefix, item.stack, "retirado de Magic Storage");
		return true;
	}

	private static void OnStationOperations(StationOpsOrig orig, object self)
	{
		if (Main.netMode != NetmodeID.Server) {
			orig(self);
			return;
		}

		// Withdraw requests waiting in the queue: (client, slot). Operation 0/1 = Withdraw / WithdrawToInventory.
		var withdrawals = new List<(int client, int slot)>();
		try {
			if (stationQueueField.GetValue(self) is IEnumerable queue) {
				foreach (object op in queue) {
					Type t = op.GetType();
					int type = Convert.ToInt32(t.GetProperty("type")?.GetValue(op));
					if (type is 0 or 1)
						withdrawals.Add((Convert.ToInt32(t.GetProperty("client")?.GetValue(op)), Convert.ToInt32(t.GetProperty("slot")?.GetValue(op))));
				}
			}
		}
		catch {
			withdrawals.Clear();
		}

		if (withdrawals.Count == 0) {
			orig(self);
			return;
		}

		List<SlotItem> before = Snapshot(self);
		orig(self);
		List<SlotItem> after = Snapshot(self);

		// Stations that disappeared from the list.
		var removed = new List<SlotItem>();
		var remaining = new List<SlotItem>(after);
		foreach (SlotItem b in before) {
			int idx = remaining.FindIndex(a => a.SameItemAs(b));
			if (idx >= 0)
				remaining.RemoveAt(idx);
			else
				removed.Add(b);
		}

		foreach ((int client, int slot) in withdrawals) {
			if (slot < 0 || slot >= before.Count)
				continue;
			SlotItem station = before[slot];
			int idx = removed.FindIndex(r => r.SameItemAs(station));
			if (idx < 0)
				continue;
			removed.RemoveAt(idx);
			ModContent.GetInstance<AntiCheatSystem>().GrantCredit(client, station.Type, station.Prefix, station.Stack, "estación retirada de Magic Storage");
		}
	}

	private static List<SlotItem> Snapshot(object craftingAccess) =>
		stationsField.GetValue(craftingAccess) is List<Item> list ? list.Select(SlotItem.Of).ToList() : new List<SlotItem>();
}

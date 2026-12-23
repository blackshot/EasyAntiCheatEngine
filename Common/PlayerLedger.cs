using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Server-side accounting for one connected player.
///
/// <para><see cref="Confirmed"/> holds the totals we consider legitimate. Every tick the real totals are
/// compared against it: decreases are always accepted (and remembered as <see cref="Debit"/>s, because they
/// can pay for a craft or a purchase), increases must be paid by credits (observed world events) or by a rule
/// (crafting, shop, fishing...). Whatever cannot be paid within the grace period is a violation.</para>
/// </summary>
public sealed class PlayerLedger
{
	private sealed class Credit
	{
		public ItemKey Key;
		public long Amount;
		public long Expiry;
		public string Reason;
	}

	private sealed class Debit
	{
		public ItemKey Key;
		public long Amount;
		public long Tick;
		public bool DuringChat;
	}

	/// <summary>Items put into a chest by this player, waiting to be backed by items that left its inventory.</summary>
	public sealed class DepositClaim
	{
		public ItemKey Key;
		public long Amount;
		public long Remaining;
		public long Tick;
		public int Chest;
		public int Slot;
	}

	public sealed class Flag
	{
		public long LastSentTick;
		public int Attempts;
		public long Amount;
	}

	private const int TalkGraceTicks = 180;
	private const int FishingCreditTicks = 120;
	private const int AlchemyFreebieCooldown = 600;

	public readonly string Name;
	public int WarmupTicks;

	/// <summary>True once a starting inventory was accepted. A later resync of the mirror must not reset it.</summary>
	public bool HasBaseline;

	public readonly Dictionary<ItemKey, long> Confirmed = new();
	public readonly Dictionary<ItemKey, long> PendingSince = new();
	public readonly Dictionary<ItemKey, Flag> Flags = new();
	public readonly Queue<long> ViolationTicks = new();

	/// <summary>Slot snapshot of the last tick in which nothing was pending (used to know which slots to revert).</summary>
	public SlotItem[] CleanSlots;
	public readonly SlotItem[] CurrentSlots;
	public readonly Dictionary<ItemKey, long> CurrentTotals = new();

	public long LockdownUntil;

	private readonly List<Credit> credits = new();
	private readonly List<DepositClaim> deposits = new();
	private readonly List<Debit> debits = new();

	private int talkNpcType = -1;
	private long lastTalkTick = long.MinValue / 2;
	private long taxReceivedThisVisit;
	private int fishingCredits;
	private long fishingExpiry;
	private int lastBobberCount;
	private long lastAlchemyFreebie = long.MinValue / 2;

	/// <summary>Why the last craft was refused (shown in the violation log).</summary>
	public string LastCraftRejection;
	private long lastCraftRejectionTick = long.MinValue / 2;

	private const int PositionSampleTicks = 10;
	private readonly Queue<(long tick, Vector2 position)> positions = new();
	private long npcRewardUntil = long.MinValue / 2;
	private int npcRewardNpc = -1;
	private const int NpcRewardTicks = 120;

	public PlayerLedger(string name, int warmupTicks)
	{
		Name = name;
		WarmupTicks = warmupTicks;
		CurrentSlots = new SlotItem[InventorySlots.Layout.Length];
		CleanSlots = new SlotItem[InventorySlots.Layout.Length];
	}

	private bool TalkingRecently(long now) => now - lastTalkTick <= TalkGraceTicks;

	// ---------------------------------------------------------------- world observations

	public void AddCredit(ItemKey key, long amount, long now, int lifetime, string reason)
	{
		if (amount > 0)
			credits.Add(new Credit { Key = key, Amount = amount, Expiry = now + lifetime, Reason = reason });
	}

	public void AddDeposit(ItemKey key, long amount, int chest, int slot, long now)
	{
		if (amount > 0)
			deposits.Add(new DepositClaim { Key = key, Amount = amount, Remaining = amount, Tick = now, Chest = chest, Slot = slot });
	}

	public void ClearDeposits() => deposits.Clear();

	/// <summary>
	/// A withdrawal from a chest that still has an unbacked deposit of the same item: those units were never
	/// legitimate, so they must not become a credit. Returns how many units are tainted.
	/// </summary>
	public long TaintedWithdrawal(int chest, ItemKey key, long amount)
	{
		long taken = 0;
		foreach (DepositClaim d in deposits) {
			if (taken >= amount)
				break;
			if (d.Chest != chest || d.Key != key || d.Remaining <= 0)
				continue;
			long n = Math.Min(d.Remaining, amount - taken);
			d.Remaining -= n;
			taken += n;
		}
		return taken;
	}

	/// <summary>
	/// Backs pending deposits with items that left the inventory (debits) or legitimate acquisitions that never
	/// showed up in the inventory (unused credits, e.g. picked up and deposited at once). Returns the claims whose
	/// grace period ended with units still unbacked.
	/// </summary>
	public List<DepositClaim> SettleDeposits(long now, AntiCheatConfig cfg)
	{
		List<DepositClaim> unbacked = null;
		for (int i = deposits.Count - 1; i >= 0; i--) {
			DepositClaim d = deposits[i];
			if (d.Remaining > 0) {
				ItemKey key = d.Key;
				d.Remaining -= ConsumeDebits(x => x.Key == key, d.Remaining, now, cfg);
			}
			if (d.Remaining > 0)
				d.Remaining -= ConsumeCredits(d.Key, d.Remaining, null);
			if (d.Remaining <= 0) {
				deposits.RemoveAt(i);
			}
			else if (now - d.Tick >= cfg.DepositGraceTicks) {
				(unbacked ??= new List<DepositClaim>()).Add(d);
				deposits.RemoveAt(i);
			}
		}
		return unbacked;
	}

	public void UpdateNpcChat(Player p, long now)
	{
		if (p.talkNPC >= 0 && p.talkNPC < Main.maxNPCs && Main.npc[p.talkNPC].active) {
			int type = Main.npc[p.talkNPC].type;
			if (type != talkNpcType || !TalkingRecently(now))
				taxReceivedThisVisit = 0;
			talkNpcType = type;
			lastTalkTick = now;
		}
	}

	/// <summary>Remembers where the player was in the last seconds, so a craft right before moving away still counts its stations.</summary>
	public void SamplePosition(Player p, long now, int keepTicks)
	{
		if (now % PositionSampleTicks == 0)
			positions.Enqueue((now, p.position));
		while (positions.Count > 0 && now - positions.Peek().tick > keepTicks)
			positions.Dequeue();
	}

	/// <summary>Current position first, then older samples (top-left corner, like Player.position).</summary>
	public IEnumerable<Vector2> RecentPositions(Player p)
	{
		yield return p.position;
		foreach (var sample in positions.Reverse())
			yield return sample.position;
	}

	public void UpdateFishing(int bobbersOwned, long now)
	{
		if (bobbersOwned < lastBobberCount) {
			// A bobber disappeared: the line was reeled in, and a catch goes straight to the inventory.
			fishingCredits += lastBobberCount - bobbersOwned;
			fishingExpiry = now + FishingCreditTicks;
		}
		lastBobberCount = bobbersOwned;
		if (now > fishingExpiry)
			fishingCredits = 0;
	}

	public void Expire(long now, AntiCheatConfig cfg)
	{
		credits.RemoveAll(c => c.Amount <= 0 || c.Expiry < now);
		bool talking = TalkingRecently(now);
		// Items placed in client-only NPC slots (reforge, guide) stay "parked" while the chat is open.
		debits.RemoveAll(d => d.Amount <= 0 || (now - d.Tick > cfg.DebitLifetimeTicks && !(d.DuringChat && talking)));
	}

	// ---------------------------------------------------------------- per tick accounting

	public void RecordDecrease(ItemKey key, long amount, long now)
	{
		debits.Add(new Debit { Key = key, Amount = amount, Tick = now, DuringChat = TalkingRecently(now) });
	}

	/// <summary>Tries to explain an increase of <paramref name="amount"/> units of <paramref name="key"/>. Returns how much was explained.</summary>
	public long Justify(Player player, ItemKey key, long amount, long now, AntiCheatConfig cfg, List<string> why)
	{
		long left = amount;

		left -= ConsumeCredits(key, left, why);
		if (left > 0)
			left -= ConsumeReturns(key, left, now, cfg, why);
		if (left > 0)
			left -= TryNpcReward(left, now, cfg, why);

		if (key.IsCoins) {
			if (left > 0)
				left -= TrySell(left, now, cfg, why);
			if (left > 0)
				left -= TryTaxCollector(left, now, cfg, why);
		}
		else {
			if (left > 0)
				left -= TryCraft(player, key.Type, left, now, cfg, why);
			if (left > 0)
				left -= TryTransform(key.Type, left, now, cfg, why);
			if (left > 0)
				left -= TryReforge(key, left, now, cfg, why);
			if (left > 0)
				left -= TryShop(key.Type, left, now, cfg, why);
			if (left > 0)
				left -= TryFishing(left, cfg, why);
		}

		return amount - left;
	}

	// ---------------------------------------------------------------- rules

	private long ConsumeCredits(ItemKey key, long max, List<string> why)
	{
		long taken = 0;
		foreach (Credit c in credits) {
			if (taken >= max)
				break;
			if (c.Key != key || c.Amount <= 0)
				continue;
			long n = Math.Min(c.Amount, max - taken);
			c.Amount -= n;
			taken += n;
			why?.Add($"{c.Reason} ({n})");
		}
		return taken;
	}

	private long AvailableDebits(Func<Debit, bool> match, long now, AntiCheatConfig cfg)
	{
		long sum = 0;
		foreach (Debit d in debits)
			if (d.Amount > 0 && now - d.Tick <= cfg.DebitLifetimeTicks && match(d))
				sum += d.Amount;
		return sum;
	}

	private long ConsumeDebits(Func<Debit, bool> match, long max, long now, AntiCheatConfig cfg)
	{
		long taken = 0;
		foreach (Debit d in debits) {
			if (taken >= max)
				break;
			if (d.Amount <= 0 || now - d.Tick > cfg.DebitLifetimeTicks || !match(d))
				continue;
			long n = Math.Min(d.Amount, max - taken);
			d.Amount -= n;
			taken += n;
		}
		return taken;
	}

	/// <summary>The same item left the inventory a moment ago (slot shuffle, loadout swap, NPC slot).</summary>
	private long ConsumeReturns(ItemKey key, long max, long now, AntiCheatConfig cfg, List<string> why)
	{
		bool talking = TalkingRecently(now);
		long taken = 0;
		foreach (Debit d in debits) {
			if (taken >= max)
				break;
			if (d.Key != key || d.Amount <= 0)
				continue;
			if (now - d.Tick > cfg.ReturnWindowTicks && !(d.DuringChat && talking))
				continue;
			long n = Math.Min(d.Amount, max - taken);
			d.Amount -= n;
			taken += n;
		}
		if (taken > 0)
			why?.Add($"devuelto al inventario ({taken})");
		return taken;
	}

	private long TryCraft(Player player, int type, long amount, long now, AntiCheatConfig cfg, List<string> why)
	{
		List<Recipe> recipes = RecipeIndex.ForResult(type);
		if (recipes == null)
			return 0;

		foreach (Recipe r in recipes) {
			if (r.Disabled)
				continue;

			int perCraft = Math.Max(1, r.createItem.stack);
			long crafts = (amount + perCraft - 1) / perCraft;
			bool alchemy = RecipeIndex.IsAlchemy(r);
			long sumNeed = 0, sumHave = 0;
			bool allIngredientsOk = true, allHeld = true, any = false;

			foreach (Item req in r.requiredItem) {
				if (req == null || req.IsAir)
					continue;
				any = true;
				long need = req.stack * crafts;
				long have = IngredientDebits(r, req, now, cfg) ;
				sumNeed += need;
				sumHave += Math.Min(need, have);
				if (have < (long)Math.Ceiling(need * cfg.CraftIngredientRatio))
					allIngredientsOk = false;
				if (HeldOf(r, req) < req.stack)
					allHeld = false;
			}
			if (!any)
				continue;

			bool accepted, freebie = false;
			if (!alchemy) {
				accepted = allIngredientsOk;
			}
			else {
				// Alchemy table: every ingredient has a 1/3 chance of not being consumed.
				accepted = sumHave >= (long)Math.Ceiling(sumNeed * 0.25);
				if (!accepted && crafts == 1 && allHeld && now - lastAlchemyFreebie > AlchemyFreebieCooldown)
					accepted = freebie = true; // nothing was consumed this time, but the ingredients are still in the inventory
			}
			if (!accepted)
				continue;

			// Ingredients match: the player must also have been next to the required crafting stations.
			string stationProblem = StationCheck.Check(r, player, this, cfg);
			if (stationProblem != null) {
				LastCraftRejection = $"{Lang.GetItemNameValue(type)}: ingredientes consumidos pero {stationProblem}";
				lastCraftRejectionTick = now;
				continue;
			}
			if (freebie)
				lastAlchemyFreebie = now;

			foreach (Item req in r.requiredItem) {
				if (req == null || req.IsAir)
					continue;
				long need = req.stack * crafts;
				long coin = ItemKey.CoinValue(req.type);
				if (coin > 0)
					ConsumeDebits(d => d.Key.IsCoins, need * coin, now, cfg);
				else
					ConsumeDebits(d => !d.Key.IsCoins && RecipeIndex.Accepts(r, req.type, d.Key.Type), need, now, cfg);
			}
			why?.Add($"crafteo x{crafts} ({Lang.GetItemNameValue(type)})");
			return Math.Min(amount, crafts * perCraft);
		}
		return 0;
	}

	private long IngredientDebits(Recipe r, Item req, long now, AntiCheatConfig cfg)
	{
		long coin = ItemKey.CoinValue(req.type);
		if (coin > 0)
			return AvailableDebits(d => d.Key.IsCoins, now, cfg) / coin;
		return AvailableDebits(d => !d.Key.IsCoins && RecipeIndex.Accepts(r, req.type, d.Key.Type), now, cfg);
	}

	private long HeldOf(Recipe r, Item req)
	{
		long held = 0;
		foreach (var (key, amount) in CurrentTotals)
			if (!key.IsCoins && RecipeIndex.Accepts(r, req.type, key.Type))
				held += amount;
		return held;
	}

	/// <summary>Items that change type in place: buckets filled/poured, Shellphone modes.</summary>
	private static readonly int[][] TransformGroups = {
		new int[] { ItemID.EmptyBucket, ItemID.WaterBucket, ItemID.LavaBucket, ItemID.HoneyBucket },
		new int[] { ItemID.Shellphone, ItemID.ShellphoneSpawn, ItemID.ShellphoneOcean, ItemID.ShellphoneHell, ItemID.ShellphoneDummy },
	};

	private long TryTransform(int type, long amount, long now, AntiCheatConfig cfg, List<string> why)
	{
		foreach (int[] group in TransformGroups) {
			if (Array.IndexOf(group, type) < 0)
				continue;
			long n = ConsumeDebits(d => d.Key.Type != type && Array.IndexOf(group, d.Key.Type) >= 0, amount, now, cfg);
			if (n > 0)
				why?.Add($"transformación de item ({n})");
			return n;
		}
		return 0;
	}

	private long TryReforge(ItemKey key, long amount, long now, AntiCheatConfig cfg, List<string> why)
	{
		if (key.Prefix == 0 || !TalkingRecently(now) || talkNpcType != NPCID.GoblinTinkerer)
			return 0;
		long n = ConsumeDebits(d => d.Key.Type == key.Type && d.Key.Prefix != key.Prefix, amount, now, cfg);
		if (n > 0)
			why?.Add($"reforja ({n})");
		return n;
	}

	private long TryShop(int type, long amount, long now, AntiCheatConfig cfg, List<string> why)
	{
		if (!TalkingRecently(now))
			return 0;

		long unit = RecipeIndex.Value(new ItemKey(type, 0));
		// The cheapest a shop item can be is its sell value (buy-back); happiness and discount card only lower the buy price so far.
		long minCost = Math.Max(1, unit * amount / 5 * 9 / 10);
		long coins = AvailableDebits(d => d.Key.IsCoins, now, cfg);
		if (coins >= minCost) {
			ConsumeDebits(d => d.Key.IsCoins, Math.Min(coins, Math.Max(minCost, unit * amount)), now, cfg);
			why?.Add($"compra a NPC ({amount})");
			return amount;
		}

		// Tavernkeep sells for Defender Medals.
		long medals = AvailableDebits(d => d.Key.Type == ItemID.DefenderMedal, now, cfg);
		if (talkNpcType == NPCID.DD2Bartender && medals > 0) {
			ConsumeDebits(d => d.Key.Type == ItemID.DefenderMedal, medals, now, cfg);
			why?.Add($"compra con medallas ({amount})");
			return amount;
		}
		return 0;
	}

	/// <summary>Coins increase while talking to an NPC: must be backed by items that left the inventory (sold).</summary>
	private long TrySell(long copper, long now, AntiCheatConfig cfg, List<string> why)
	{
		if (!TalkingRecently(now))
			return 0;

		const double tolerance = 1.4; // NPC happiness can change prices
		long covered = 0;
		foreach (Debit d in debits) {
			if (covered >= copper)
				break;
			if (d.Key.IsCoins || d.Amount <= 0 || now - d.Tick > cfg.DebitLifetimeTicks)
				continue;
			double unitSell = RecipeIndex.Value(d.Key) / 5.0 * tolerance;
			if (unitSell <= 0)
				continue;
			long unitsNeeded = (long)Math.Ceiling((copper - covered) / unitSell);
			long units = Math.Min(d.Amount, unitsNeeded);
			d.Amount -= units;
			covered += (long)(units * unitSell);
		}
		covered = Math.Min(covered, copper);
		if (covered > 0)
			why?.Add($"venta a NPC ({ItemKey.FormatCoins(covered)})");
		return covered;
	}

	private long TryTaxCollector(long copper, long now, AntiCheatConfig cfg, List<string> why)
	{
		if (!TalkingRecently(now) || talkNpcType != NPCID.TaxCollector)
			return 0;
		long n = Math.Min(copper, Math.Max(0, cfg.TaxCollectorMaxCopper - taxReceivedThisVisit));
		taxReceivedThisVisit += n;
		if (n > 0)
			why?.Add($"recaudador de impuestos ({ItemKey.FormatCoins(n)})");
		return n;
	}

	/// <summary>
	/// Some NPCs put their reward straight into the inventory: the Angler (after handing in the quest fish)
	/// and the Dye Trader (after handing in a Strange Plant). The hand-in opens a short reward window.
	/// </summary>
	private long TryNpcReward(long amount, long now, AntiCheatConfig cfg, List<string> why)
	{
		if (!TalkingRecently(now))
			return 0;
		if (now > npcRewardUntil || npcRewardNpc != talkNpcType) {
			Func<Debit, bool> handIn = talkNpcType switch {
				NPCID.Angler => d => Array.IndexOf(Main.anglerQuestItemNetIDs, d.Key.Type) >= 0,
				NPCID.DyeTrader => d => d.Key.Type is ItemID.StrangePlant1 or ItemID.StrangePlant2 or ItemID.StrangePlant3 or ItemID.StrangePlant4,
				_ => null
			};
			if (handIn == null || ConsumeDebits(handIn, 1, now, cfg) == 0)
				return 0;
			npcRewardUntil = now + NpcRewardTicks;
			npcRewardNpc = talkNpcType;
		}
		why?.Add($"recompensa de NPC {talkNpcType} ({amount})");
		return amount;
	}

	private long TryFishing(long amount, AntiCheatConfig cfg, List<string> why)
	{
		if (fishingCredits <= 0 || amount > cfg.FishingMaxStack)
			return 0;
		fishingCredits--;
		why?.Add($"pesca ({amount})");
		return amount;
	}

	// ---------------------------------------------------------------- violations

	public int ViolationsInWindow(long now, long windowTicks)
	{
		while (ViolationTicks.Count > 0 && now - ViolationTicks.Peek() > windowTicks)
			ViolationTicks.Dequeue();
		return ViolationTicks.Count;
	}

	public string DescribeRecentActivity(long now)
	{
		var parts = new List<string>();
		if (TalkingRecently(now))
			parts.Add($"hablando con NPC {talkNpcType}");
		if (LastCraftRejection != null && now - lastCraftRejectionTick <= 300)
			parts.Add("crafteo rechazado: " + LastCraftRejection);
		var recentDebits = debits.Where(d => d.Amount > 0).Take(8).Select(d => d.Key.Describe(d.Amount)).ToList();
		if (recentDebits.Count > 0)
			parts.Add("consumos recientes: " + string.Join(", ", recentDebits));
		var openCredits = credits.Where(c => c.Amount > 0).Take(8).Select(c => $"{c.Key.Describe(c.Amount)} [{c.Reason}]").ToList();
		if (openCredits.Count > 0)
			parts.Add("créditos abiertos: " + string.Join(", ", openCredits));
		return parts.Count > 0 ? string.Join(" | ", parts) : "sin actividad reciente";
	}
}

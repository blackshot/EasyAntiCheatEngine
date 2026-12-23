using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Identity of an item for ledger purposes. Coins are collapsed into a single key whose
/// amount is measured in copper, so converting 100 copper into 1 silver is neutral.
/// </summary>
public readonly record struct ItemKey(int Type, int Prefix)
{
	public const int CoinType = -1;
	public static readonly ItemKey Coins = new(CoinType, 0);

	public bool IsCoins => Type == CoinType;

	public static long CoinValue(int type) => type switch {
		ItemID.CopperCoin => 1,
		ItemID.SilverCoin => 100,
		ItemID.GoldCoin => 10_000,
		ItemID.PlatinumCoin => 1_000_000,
		_ => 0
	};

	/// <summary>Converts (type, prefix, stack) into a ledger key and the amount it is worth in that key.</summary>
	public static ItemKey From(int type, int prefix, long stack, out long amount)
	{
		long coin = CoinValue(type);
		if (coin > 0) {
			amount = coin * stack;
			return Coins;
		}
		amount = stack;
		return new ItemKey(type, prefix);
	}

	public static bool TryFrom(Item item, out ItemKey key, out long amount)
	{
		if (item == null || item.IsAir) {
			key = default;
			amount = 0;
			return false;
		}
		key = From(item.type, item.prefix, item.stack, out amount);
		return true;
	}

	public string Describe(long amount)
	{
		if (IsCoins)
			return $"Monedas {FormatCoins(amount)}";

		string internalName = Type < ItemID.Count ? ItemID.Search.GetName(Type) : ItemLoader.GetItem(Type)?.FullName ?? "?";
		string prefix = Prefix != 0 ? $", prefix {Prefix}" : "";
		return $"{amount}x {Lang.GetItemNameValue(Type)} ({internalName}, id {Type}{prefix})";
	}

	/// <summary>
	/// Text for a chat message shown to players: Terraria item chat tags ([i/s25:3]) render the icon and the item name
	/// in each player's own language. Coins are written as an amount.
	/// </summary>
	public string ChatTag(long amount)
	{
		if (IsCoins)
			return FormatCoins(amount);
		return Prefix > 0 ? $"{amount}x [i/p{Prefix}:{Type}]" : $"[i/s{amount}:{Type}]";
	}

	public static string FormatCoins(long copper)
	{
		long p = copper / 1_000_000, g = copper / 10_000 % 100, s = copper / 100 % 100, c = copper % 100;
		return $"{p}p {g}g {s}s {c}c";
	}
}

/// <summary>Lightweight snapshot of one inventory slot.</summary>
public readonly record struct SlotItem(int Type, int Prefix, int Stack)
{
	public bool IsAir => Type <= 0 || Stack <= 0;

	public static SlotItem Of(Item item) => item == null || item.IsAir ? default : new SlotItem(item.type, item.prefix, item.stack);

	public bool SameItemAs(SlotItem other) => Type == other.Type && Prefix == other.Prefix;
}

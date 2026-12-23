using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Items taken out of a chest because they were deposited without being backed by the player's inventory.
/// Nothing is destroyed: entries are saved to &lt;save folder&gt;/AntiCheatEngine/quarantine.json and the owner can
/// give them back with "anticheat restore &lt;id&gt;" if it was a false positive.
/// </summary>
public static class Quarantine
{
	public sealed class Entry
	{
		public int Id { get; set; }
		public DateTime Time { get; set; }
		public string World { get; set; }
		public string Player { get; set; }
		public int Type { get; set; } // ItemKey.CoinType (-1) for coins, amount in copper
		public int Prefix { get; set; }
		public long Amount { get; set; }
		public int ChestX { get; set; }
		public int ChestY { get; set; }
		public bool Restored { get; set; }

		public string Describe() => $"#{Id} {Time:yyyy-MM-dd HH:mm} {Player}: {new ItemKey(Type, Prefix).Describe(Amount)} (cofre en {ChestX},{ChestY}){(Restored ? " [devuelto]" : "")}";
	}

	private static List<Entry> entries;
	private static List<Entry> testBackup;

	private static string FilePath => Path.Combine(Main.SavePath, "AntiCheatEngine", "quarantine.json");

	private static List<Entry> Entries {
		get {
			if (entries != null)
				return entries;
			try {
				entries = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? new() : new();
			}
			catch (Exception e) {
				ModContent.GetInstance<EasyAntiCheatEngine>().Logger.Error("Could not read quarantine.json", e);
				entries = new();
			}
			return entries;
		}
	}

	private static void Save()
	{
		if (testBackup != null)
			return; // self-test: memory only
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
			File.WriteAllText(FilePath, JsonSerializer.Serialize(Entries, new JsonSerializerOptions { WriteIndented = true }));
		}
		catch (Exception e) {
			ModContent.GetInstance<EasyAntiCheatEngine>().Logger.Error("Could not write quarantine.json", e);
		}
	}

	public static Entry Add(string player, ItemKey key, long amount, int chestX, int chestY)
	{
		var e = new Entry {
			Id = Entries.Count == 0 ? 1 : Entries.Max(x => x.Id) + 1,
			Time = DateTime.Now, World = Main.worldName, Player = player,
			Type = key.Type, Prefix = key.Prefix, Amount = amount, ChestX = chestX, ChestY = chestY
		};
		Entries.Add(e);
		Save();
		return e;
	}

	public static IEnumerable<Entry> Pending => Entries.Where(e => !e.Restored);

	public static Entry Find(int id) => Entries.FirstOrDefault(e => e.Id == id);

	public static void MarkRestored(Entry e)
	{
		e.Restored = true;
		Save();
	}

	public static void BeginTest()
	{
		testBackup = Entries.ToList();
	}

	public static void EndTest()
	{
		if (testBackup == null)
			return;
		entries = testBackup;
		testBackup = null;
	}

	public static void Unload()
	{
		entries = null;
		testBackup = null;
	}

	/// <summary>Drops <paramref name="amount"/> of an item (or copper value for coins) in the world next to a player.</summary>
	public static void DropFor(Player target, int type, int prefix, long amount)
	{
		var source = new EntitySource_Misc("AntiCheat");
		void Drop(int t, int stack, int pre)
		{
			int index = Item.NewItem(source, target.getRect(), t, stack, prefixGiven: pre);
			if (index >= 0 && index < Main.maxItems) {
				Main.item[index].playerIndexTheItemIsReservedFor = target.whoAmI;
				NetMessage.SendData(MessageID.SyncItem, -1, -1, null, index, 1f);
			}
		}

		if (type == ItemKey.CoinType) {
			foreach (int coin in new[] { ItemID.PlatinumCoin, ItemID.GoldCoin, ItemID.SilverCoin, ItemID.CopperCoin }) {
				long unit = ItemKey.CoinValue(coin);
				long n = amount / unit;
				amount -= n * unit;
				while (n > 0) {
					int stack = (int)Math.Min(n, 9999);
					Drop(coin, stack, 0);
					n -= stack;
				}
			}
			return;
		}

		int maxStack = Math.Max(1, ContentSamples.ItemsByType[type].maxStack);
		while (amount > 0) {
			int stack = (int)Math.Min(amount, maxStack);
			Drop(type, stack, prefix);
			amount -= stack;
		}
	}
}

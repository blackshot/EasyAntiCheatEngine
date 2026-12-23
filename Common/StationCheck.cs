using System.Collections.Generic;
using System.Linq;
using EasyAntiCheatEngine.Common.Compat;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Server-side check that a crafted item was made next to its crafting stations.
///
/// The server knows every tile of the map and where each player is, so it scans the tiles around where the player
/// is or was in the last seconds, with the same range and equivalences as the game's Player.AdjTiles
/// (vanilla ones such as "Hellforge counts as Furnace", and modded ones from ModTile.AdjTiles).
///
/// Magic Storage: crafting through its UI arrives as a world drop, so it never reaches this check. For mixed cases,
/// stations stored in nearby Crafting Accesses count too, and carrying a Portable Crafting Access skips the check.
/// </summary>
public static class StationCheck
{
	public static void Unload()
	{
	}

	/// <summary>
	/// Same scan as the game's Player.AdjTiles (tModLoader 2026.10), reimplemented here because other mods hook
	/// Player.AdjTiles and their hooks can fail outside a real client (seen with the self-test: NullReferenceException).
	/// Uses the Artisan Loaf range (8x7 tiles) for everyone, since the server may not know who ate it.
	/// </summary>
	private static void ScanStations(Vector2 position, int width, int height, HashSet<int> tiles)
	{
		const int rangeX = 4 + 4, rangeY = 3 + 4;
		int cx = (int)((position.X + width / 2f) / 16f);
		int cy = (int)((position.Y + height) / 16f);
		for (int x = cx - rangeX; x <= cx + rangeX; x++) {
			for (int y = cy - rangeY; y < cy + rangeY; y++) {
				if (!WorldGen.InWorld(x, y))
					continue;
				Tile tile = Main.tile[x, y];
				if (tile.HasTile)
					AddWithEquivalents(tile.TileType, tiles);
			}
		}
	}

	/// <summary>Returns null if the stations were there, otherwise a description of what was missing.</summary>
	public static string Check(Recipe recipe, Player player, PlayerLedger ledger, AntiCheatConfig cfg)
	{
		if (!cfg.RequireCraftingStation)
			return null;

		List<int> required = recipe.requiredTile.Where(t => t >= 0).ToList();
		if (required.Count == 0)
			return null; // crafted by hand

		if (HoldsExemptItem(ledger, cfg))
			return null;

		float range = cfg.ContainerRangeTiles * 16f;
		var found = new HashSet<int>();

		foreach (Vector2 position in ledger.RecentPositions(player)) {
			found.Clear();
			ScanStations(position, player.width, player.height, found);
			MagicStorageCompat.AddNearbyStationTiles(position + new Vector2(player.width / 2f, player.height / 2f), range, found);

			if (required.All(found.Contains))
				return null;
		}

		return "sin estación cercana (" + string.Join(", ", required.Select(TileName)) + ")";
	}

	private static bool HoldsExemptItem(PlayerLedger ledger, AntiCheatConfig cfg)
	{
		int portable = MagicStorageCompat.PortableCraftingAccessType;
		foreach (ItemKey key in ledger.CurrentTotals.Keys) {
			if (key.IsCoins)
				continue;
			if (key.Type == portable)
				return true;
			foreach (var def in cfg.CraftingStationExemptItems)
				if (def != null && !def.IsUnloaded && def.Type == key.Type)
					return true;
		}
		return false;
	}

	/// <summary>Adds a station tile plus the tiles it also counts as (same rules the game uses in Player.AdjTiles).</summary>
	public static void AddWithEquivalents(int tile, HashSet<int> tiles)
	{
		if (tile < 0)
			return;
		tiles.Add(tile);
		switch (tile) {
			case TileID.Hellforge:
			case TileID.GlassKiln:
				tiles.Add(TileID.Furnaces);
				break;
			case TileID.AdamantiteForge:
				tiles.Add(TileID.Furnaces);
				tiles.Add(TileID.Hellforge);
				break;
			case TileID.MythrilAnvil:
				tiles.Add(TileID.Anvils);
				break;
			case TileID.AlchemyTable:
				tiles.Add(TileID.Bottles);
				tiles.Add(TileID.Tables);
				break;
			case TileID.BewitchingTable:
			case TileID.WarTable:
			case TileID.PicnicTable:
				tiles.Add(TileID.Tables);
				break;
		}
		int[] modded = TileLoader.GetTile(tile)?.AdjTiles;
		if (modded != null)
			foreach (int t in modded)
				tiles.Add(t);
	}

	private static string TileName(int tile) =>
		tile < TileID.Count ? TileID.Search.GetName(tile) : TileLoader.GetTile(tile)?.FullName ?? tile.ToString();
}

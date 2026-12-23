using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace EasyAntiCheatEngine.Common;

/// <summary>Recipes indexed by result type, plus item value lookups. Built lazily on the server.</summary>
public static class RecipeIndex
{
	private static Dictionary<int, List<Recipe>> byResult;
	private static readonly Dictionary<ItemKey, long> valueCache = new();

	public static List<Recipe> ForResult(int type)
	{
		if (byResult == null) {
			byResult = new Dictionary<int, List<Recipe>>();
			for (int i = 0; i < Recipe.numRecipes; i++) {
				Recipe r = Main.recipe[i];
				if (r?.createItem == null || r.createItem.IsAir)
					continue;
				if (!byResult.TryGetValue(r.createItem.type, out var list))
					byResult[r.createItem.type] = list = new List<Recipe>();
				list.Add(r);
			}
		}
		return byResult.GetValueOrDefault(type);
	}

	/// <summary>Does <paramref name="recipe"/> accept item <paramref name="candidate"/> for the ingredient <paramref name="ingredient"/> (recipe groups such as "Any Wood")?</summary>
	public static bool Accepts(Recipe recipe, int ingredient, int candidate)
	{
		if (candidate == ingredient)
			return true;
		foreach (int groupId in recipe.acceptedGroups) {
			if (RecipeGroup.recipeGroups.TryGetValue(groupId, out RecipeGroup group)
				&& group.ContainsItem(ingredient) && group.ContainsItem(candidate))
				return true;
		}
		return false;
	}

	public static bool IsAlchemy(Recipe recipe) => recipe.requiredTile.Contains(TileID.Bottles);

	/// <summary>Buy value of one unit, prefix included.</summary>
	public static long Value(ItemKey key)
	{
		if (key.IsCoins)
			return 1;
		if (valueCache.TryGetValue(key, out long v))
			return v;
		var item = new Item();
		item.SetDefaults(key.Type);
		if (key.Prefix > 0)
			item.Prefix(key.Prefix);
		return valueCache[key] = item.value;
	}

	public static void Unload()
	{
		byResult = null;
		valueCache.Clear();
	}
}

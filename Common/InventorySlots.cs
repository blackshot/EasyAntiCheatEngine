using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>Every player-owned container that is synced to the server.</summary>
public enum Container : byte
{
	Inventory, // 0-57 inventory, 58 = item on the cursor
	Armor,
	Dye,
	Misc,
	MiscDye,
	Bank1, // Piggy bank
	Bank2, // Safe
	Bank3, // Defender's forge
	Bank4, // Void vault
	Trash,
	Loadout1Armor,
	Loadout1Dye,
	Loadout2Armor,
	Loadout2Dye,
	Loadout3Armor,
	Loadout3Dye,
	// Accessory slots added by mods (tModLoader's ModAccessorySlotPlayer, synced by tModLoader itself)
	ModAccessory,
	ModDye,
	ModLoadout1Accessory,
	ModLoadout1Dye,
	ModLoadout2Accessory,
	ModLoadout2Dye,
	ModLoadout3Accessory,
	ModLoadout3Dye,
}

public readonly record struct SlotRef(Container Container, int Index);

/// <summary>
/// All the player's containers are treated as one pool: moving an item from the inventory to the
/// piggy bank, a loadout or a modded accessory slot does not change totals, so it never needs a justification.
/// </summary>
public static class InventorySlots
{
	public const int MouseSlot = 58;
	private const Container LastContainer = Container.ModLoadout3Dye;

	private static SlotRef[] layout;

	// tModLoader keeps modded accessory slots in an internal ModPlayer; read it by reflection.
	private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
	private static bool modSlotsResolved;
	private static ModPlayer modSlotTemplate;
	private static FieldInfo exAccessoryField, exDyesField, exLoadoutsField;
	private static PropertyInfo loadoutAccessoryProp, loadoutDyesProp;

	public static SlotRef[] Layout {
		get {
			if (layout != null)
				return layout;

			// Array sizes are identical for every Player instance, so any slot works as a template.
			Player template = Main.player[0] ?? new Player();
			var list = new List<SlotRef>();
			for (Container c = Container.Inventory; c <= LastContainer; c++) {
				int count = c == Container.Trash ? 1 : Array(template, c)?.Length ?? 0;
				for (int i = 0; i < count; i++)
					list.Add(new SlotRef(c, i));
			}
			layout = list.ToArray();
			return layout;
		}
	}

	public static void Unload()
	{
		layout = null;
		modSlotsResolved = false;
		modSlotTemplate = null;
		exAccessoryField = exDyesField = exLoadoutsField = null;
		loadoutAccessoryProp = loadoutDyesProp = null;
	}

	public static bool IsModded(Container c) => c >= Container.ModAccessory;

	public static Item[] Array(Player p, Container c) => c switch {
		Container.Inventory => p.inventory,
		Container.Armor => p.armor,
		Container.Dye => p.dye,
		Container.Misc => p.miscEquips,
		Container.MiscDye => p.miscDyes,
		Container.Bank1 => p.bank.item,
		Container.Bank2 => p.bank2.item,
		Container.Bank3 => p.bank3.item,
		Container.Bank4 => p.bank4.item,
		Container.Loadout1Armor => p.Loadouts[0].Armor,
		Container.Loadout1Dye => p.Loadouts[0].Dye,
		Container.Loadout2Armor => p.Loadouts[1].Armor,
		Container.Loadout2Dye => p.Loadouts[1].Dye,
		Container.Loadout3Armor => p.Loadouts[2].Armor,
		Container.Loadout3Dye => p.Loadouts[2].Dye,
		_ when IsModded(c) => ModArray(p, c),
		_ => null
	};

	private static void ResolveModSlots()
	{
		if (modSlotsResolved)
			return;
		modSlotsResolved = true;
		try {
			if (!ModContent.TryFind("ModLoader/ModAccessorySlotPlayer", out modSlotTemplate))
				return;
			Type t = modSlotTemplate.GetType();
			exAccessoryField = t.GetField("exAccessorySlot", AnyInstance);
			exDyesField = t.GetField("exDyesAccessory", AnyInstance);
			exLoadoutsField = t.GetField("exLoadouts", AnyInstance);
			Type loadoutType = exLoadoutsField?.FieldType.GetElementType();
			loadoutAccessoryProp = loadoutType?.GetProperty("ExAccessorySlot", AnyInstance);
			loadoutDyesProp = loadoutType?.GetProperty("ExDyesAccessory", AnyInstance);

			var logger = ModContent.GetInstance<EasyAntiCheatEngine>().Logger;
			if (exAccessoryField == null || exDyesField == null)
				logger.Warn("Modded accessory slots NOT tracked (tModLoader internals changed): moving items into them may be flagged as cheating.");
			else if (loadoutAccessoryProp == null || loadoutDyesProp == null)
				logger.Warn("Modded accessory slots tracked, but not their loadout copies (tModLoader internals changed).");
			else
				logger.Info("Modded accessory slots tracked (active + 3 loadouts).");
		}
		catch (Exception e) {
			ModContent.GetInstance<EasyAntiCheatEngine>().Logger.Warn("Modded accessory slots will not be tracked: " + e.Message);
			modSlotTemplate = null;
		}
	}

	private static Item[] ModArray(Player p, Container c)
	{
		ResolveModSlots();
		if (modSlotTemplate == null)
			return null;
		try {
			ModPlayer mp = p.GetModPlayer(modSlotTemplate);
			var active = exAccessoryField?.GetValue(mp) as Item[];
			var activeDyes = exDyesField?.GetValue(mp) as Item[];
			switch (c) {
				case Container.ModAccessory:
					return active;
				case Container.ModDye:
					return activeDyes;
			}

			int loadout = (c - Container.ModLoadout1Accessory) / 2;
			bool dyes = (c - Container.ModLoadout1Accessory) % 2 == 1;
			if (exLoadoutsField?.GetValue(mp) is not IList loadouts || loadout >= loadouts.Count || loadouts[loadout] == null)
				return null;
			var arr = (dyes ? loadoutDyesProp : loadoutAccessoryProp)?.GetValue(loadouts[loadout]) as Item[];
			// Never count the same array twice (the active loadout may share storage with the active slots).
			return ReferenceEquals(arr, active) || ReferenceEquals(arr, activeDyes) ? null : arr;
		}
		catch {
			return null;
		}
	}

	public static Item Get(Player p, SlotRef s)
	{
		if (s.Container == Container.Trash)
			return p.trashItem;
		return GetFrom(Array(p, s.Container), s.Index);
	}

	private static Item GetFrom(Item[] arr, int index) => arr != null && index >= 0 && index < arr.Length ? arr[index] : null;

	public static void Set(Player p, SlotRef s, Item item)
	{
		if (s.Container == Container.Trash) {
			p.trashItem = item;
			return;
		}
		Item[] arr = Array(p, s.Container);
		if (arr != null && s.Index >= 0 && s.Index < arr.Length)
			arr[s.Index] = item;
	}

	/// <summary>Slot id used by vanilla MessageID.SyncEquipment, or -1 for modded slots (tModLoader syncs those itself).</summary>
	public static int VanillaSlotId(SlotRef s) => s.Container switch {
		Container.Inventory => PlayerItemSlotID.Inventory0 + s.Index,
		Container.Armor => PlayerItemSlotID.Armor0 + s.Index,
		Container.Dye => PlayerItemSlotID.Dye0 + s.Index,
		Container.Misc => PlayerItemSlotID.Misc0 + s.Index,
		Container.MiscDye => PlayerItemSlotID.MiscDye0 + s.Index,
		Container.Bank1 => PlayerItemSlotID.Bank1_0 + s.Index,
		Container.Bank2 => PlayerItemSlotID.Bank2_0 + s.Index,
		Container.Bank3 => PlayerItemSlotID.Bank3_0 + s.Index,
		Container.Bank4 => PlayerItemSlotID.Bank4_0 + s.Index,
		Container.Trash => PlayerItemSlotID.TrashItem,
		Container.Loadout1Armor => PlayerItemSlotID.Loadout1_Armor_0 + s.Index,
		Container.Loadout1Dye => PlayerItemSlotID.Loadout1_Dye_0 + s.Index,
		Container.Loadout2Armor => PlayerItemSlotID.Loadout2_Armor_0 + s.Index,
		Container.Loadout2Dye => PlayerItemSlotID.Loadout2_Dye_0 + s.Index,
		Container.Loadout3Armor => PlayerItemSlotID.Loadout3_Armor_0 + s.Index,
		Container.Loadout3Dye => PlayerItemSlotID.Loadout3_Dye_0 + s.Index,
		_ => -1
	};

	/// <summary>Fills a per-slot snapshot aligned with <see cref="Layout"/>, resolving each container once (no per-slot reflection).</summary>
	public static void Snapshot(Player p, SlotItem[] snapshot)
	{
		SlotRef[] slots = Layout;
		Container cached = (Container)255;
		Item[] arr = null;
		for (int i = 0; i < slots.Length; i++) {
			SlotRef s = slots[i];
			if (s.Container != cached) {
				cached = s.Container;
				arr = s.Container == Container.Trash ? null : Array(p, s.Container);
			}
			snapshot[i] = SlotItem.Of(s.Container == Container.Trash ? p.trashItem : GetFrom(arr, s.Index));
		}
	}

	/// <summary>Sums every slot into per-key totals and fills a per-slot snapshot aligned with <see cref="Layout"/>.</summary>
	public static void Capture(Player p, Dictionary<ItemKey, long> totals, SlotItem[] snapshot)
	{
		totals.Clear();
		SlotRef[] slots = Layout;
		Container cached = (Container)255;
		Item[] arr = null;
		for (int i = 0; i < slots.Length; i++) {
			SlotRef s = slots[i];
			if (s.Container != cached) {
				cached = s.Container;
				arr = s.Container == Container.Trash ? null : Array(p, s.Container); // resolve each container once
			}
			Item item = s.Container == Container.Trash ? p.trashItem : GetFrom(arr, s.Index);
			snapshot[i] = SlotItem.Of(item);
			if (ItemKey.TryFrom(item, out ItemKey key, out long amount))
				totals[key] = totals.GetValueOrDefault(key) + amount;
		}
	}
}

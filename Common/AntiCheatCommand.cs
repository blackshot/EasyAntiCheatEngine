using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Dedicated server console command (only whoever has the server console can run it):
///   anticheat                      -> status
///   anticheat inventory on|off
///   anticheat cheatengine on|off
///   anticheat selftest             -> runs the built-in scenarios against a simulated player
///   anticheat give <jugador> <item> [cantidad] -> drops an item next to a player (admin/testing)
/// Changes are saved to the config file and synced to every connected client.
/// On Host &amp; Play, the host uses the in-game Mod Configuration menu instead.
/// </summary>
public sealed class AntiCheatCommand : ModCommand
{
	public override CommandType Type => CommandType.Console;
	public override string Command => "anticheat";
	public override string Usage => "anticheat [inventory|cheatengine] [on|off]  |  anticheat selftest  |  anticheat give <jugador> <item> [cantidad]  |  anticheat quarantine  |  anticheat restore <id> [jugador]";
	public override string Description => Language.GetTextValue("Mods.EasyAntiCheatEngine.Commands.anticheat.Description");

	public override void Action(CommandCaller caller, string input, string[] args)
	{
		AntiCheatConfig cfg = ModContent.GetInstance<AntiCheatConfig>();

		if (args.Length == 0) {
			caller.Reply($"Escáner de inventario: {OnOff(cfg.InventoryScannerEnabled)} | Escáner de Cheat Engine: {OnOff(cfg.CheatEngineScannerEnabled)}");
			caller.Reply("Uso: " + Usage);
			return;
		}

		if (args.Length == 1 && args[0] == "quarantine") {
			var quarantined = Quarantine.Pending.ToList();
			caller.Reply(quarantined.Count == 0 ? "Cuarentena vacía." : $"Cuarentena ({quarantined.Count} pendientes):");
			foreach (Quarantine.Entry e in quarantined.TakeLast(20))
				caller.Reply("  " + e.Describe());
			return;
		}

		if (args.Length >= 2 && args[0] == "restore") {
			Restore(caller, input, args);
			return;
		}

		if (args.Length >= 3 && args[0] == "give") {
			Give(caller, input, args);
			return;
		}

		if (args.Length == 1 && args[0] == "selftest") {
			ModContent.GetInstance<AntiCheatSystem>().RequestSelfTest(caller);
			return;
		}

		if (args.Length != 2 || (args[1] != "on" && args[1] != "off")) {
			caller.Reply("Uso: " + Usage, Color.Red);
			return;
		}

		bool value = args[1] == "on";
		var pending = (AntiCheatConfig)ConfigManager.GeneratePopulatedClone(cfg);
		switch (args[0]) {
			case "inventory":
				pending.InventoryScannerEnabled = value;
				break;
			case "cheatengine":
				pending.CheatEngineScannerEnabled = value;
				break;
			default:
				caller.Reply("Escáner desconocido. Usa 'inventory' o 'cheatengine'.", Color.Red);
				return;
		}

		ConfigSaveResult result = cfg.SaveChanges(pending, (text, color) => caller.Reply(text, color), silent: true, broadcast: true);
		caller.Reply($"Resultado: {result}. Escáner de inventario: {OnOff(cfg.InventoryScannerEnabled)} | Escáner de Cheat Engine: {OnOff(cfg.CheatEngineScannerEnabled)}");
	}

	/// <summary>
	/// anticheat give &lt;player&gt; &lt;item&gt; [amount]: drops the item in the world next to the player, so picking it up
	/// is a normal, credited pickup. Player: name (case-insensitive) or slot number. Item: id, vanilla internal
	/// name (e.g. Chest) or ModName/ItemName.
	/// </summary>
	private static void Give(CommandCaller caller, string input, string[] args)
	{
		if (Main.netMode != NetmodeID.Server) {
			caller.Reply("Solo en el servidor.", Color.Red);
			return;
		}

		// args are lower-cased by tModLoader; take the original casing from the input for names
		string[] raw = input.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
		string playerArg = raw.Length > 2 ? raw[2] : args[1];
		string itemArg = raw.Length > 3 ? raw[3] : args[2];

		int who = -1;
		if (int.TryParse(playerArg, out int slot) && slot >= 0 && slot < Main.maxPlayers && Main.player[slot].active)
			who = slot;
		else
			who = System.Array.FindIndex(Main.player, p => p != null && p.active && string.Equals(p.name, playerArg, System.StringComparison.OrdinalIgnoreCase));
		if (who < 0) {
			caller.Reply($"Jugador no encontrado: {playerArg}", Color.Red);
			return;
		}

		int type = 0;
		if (int.TryParse(itemArg, out int id))
			type = id;
		else if (ItemID.Search.TryGetId(itemArg, out int vanilla))
			type = vanilla;
		else if (ModContent.TryFind(itemArg, out ModItem modItem))
			type = modItem.Type;
		if (type <= 0 || type >= ItemLoader.ItemCount) {
			caller.Reply($"Item no encontrado: {itemArg} (usa el id, el nombre interno como 'Chest' o 'Mod/Item')", Color.Red);
			return;
		}

		int amount = args.Length > 3 && int.TryParse(args[3], out int n) ? System.Math.Clamp(n, 1, 9999) : 1;
		Player target = Main.player[who];
		Quarantine.DropFor(target, type, 0, amount);
		caller.Reply($"Soltado {amount}x {Lang.GetItemNameValue(type)} junto a {target.name}.");
		ViolationLog.Write("ADMIN", $"give: {amount}x {Lang.GetItemNameValue(type)} (id {type}) a {ViolationLog.DescribePlayer(who)}");
	}

	/// <summary>anticheat restore &lt;id&gt; [player]: gives a quarantined entry back (to its original player by default).</summary>
	private static void Restore(CommandCaller caller, string input, string[] args)
	{
		if (!int.TryParse(args[1], out int id) || Quarantine.Find(id) is not { } entry) {
			caller.Reply("No existe esa entrada de cuarentena. Usa 'anticheat quarantine' para ver los ids.", Color.Red);
			return;
		}
		if (entry.Restored) {
			caller.Reply($"La entrada #{id} ya fue devuelta.", Color.Red);
			return;
		}
		string[] raw = input.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
		string name = raw.Length > 3 ? raw[3] : entry.Player;
		int who = System.Array.FindIndex(Main.player, p => p != null && p.active && string.Equals(p.name, name, System.StringComparison.OrdinalIgnoreCase));
		if (who < 0) {
			caller.Reply($"'{name}' no está conectado. Indica otro jugador: anticheat restore {id} <jugador>", Color.Red);
			return;
		}
		Quarantine.DropFor(Main.player[who], entry.Type, entry.Prefix, entry.Amount);
		Quarantine.MarkRestored(entry);
		caller.Reply($"Devuelto: {entry.Describe()} a {Main.player[who].name}.");
		ViolationLog.Write("ADMIN", $"restore: {entry.Describe()} a {ViolationLog.DescribePlayer(who)}");
	}

	private static string OnOff(bool v) => v ? "ACTIVADO" : "DESACTIVADO";
}

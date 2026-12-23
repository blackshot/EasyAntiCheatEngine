using System.Collections.Generic;
using System.ComponentModel;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader.Config;

namespace EasyAntiCheatEngine.Common;

public sealed class AntiCheatConfig : ModConfig
{
	public override ConfigScope Mode => ConfigScope.ServerSide;

	/// <summary>
	/// Only the server owner may change this config:
	/// <list type="bullet">
	/// <item>Host &amp; Play: the hosting player, from the in-game Mod Configuration menu.</item>
	/// <item>Dedicated server: from the server console (<c>anticheat</c> command) or by editing the config file.</item>
	/// </list>
	/// Every other client's change request is rejected.
	/// </summary>
	public override bool AcceptClientChanges(ModConfig pendingConfig, int whoAmI, ref NetworkText message)
	{
		if (NetMessage.DoesPlayerSlotCountAsAHost(whoAmI))
			return true;
		message = NetworkText.FromLiteral("Solo el dueño del servidor puede cambiar la configuración del Anti Cheat.");
		return false;
	}

	private bool? lastInventory, lastCheatEngine;

	/// <summary>Logs scanner toggles on the server.</summary>
	public override void OnChanged()
	{
		if (Main.netMode != NetmodeID.Server)
			return;
		if (lastInventory.HasValue && lastInventory != InventoryScannerEnabled)
			ViolationLog.Write("CONFIG", $"Escáner de inventario {(InventoryScannerEnabled ? "ACTIVADO" : "DESACTIVADO")}");
		if (lastCheatEngine.HasValue && lastCheatEngine != CheatEngineScannerEnabled)
			ViolationLog.Write("CONFIG", $"Escáner de Cheat Engine {(CheatEngineScannerEnabled ? "ACTIVADO" : "DESACTIVADO")}");
		lastInventory = InventoryScannerEnabled;
		lastCheatEngine = CheatEngineScannerEnabled;
	}

	[Header("Scanners")]
	/// <summary>Server-side ledger: detects, reverts and logs unjustified inventory changes.</summary>
	[DefaultValue(true)]
	public bool InventoryScannerEnabled { get; set; } = true;

	/// <summary>Client-side scan for Cheat Engine. Turn it off to use Cheat Engine yourself (it is off for everyone while off).</summary>
	[DefaultValue(true)]
	public bool CheatEngineScannerEnabled { get; set; } = true;

	[Header("General")]
	/// <summary>If false, violations are only logged (the item is kept and accepted into the ledger).</summary>
	[DefaultValue(true)]
	public bool RevertIllegitimateItems { get; set; } = true;

	[DefaultValue(true)]
	public bool NotifyOffender { get; set; } = true;

	[DefaultValue(false)]
	public bool BroadcastDetections { get; set; }

	/// <summary>Logs every justified increase too. Very noisy; use it to tune false positives.</summary>
	[DefaultValue(false)]
	public bool VerboseLog { get; set; }

	[Header("Timing")]
	/// <summary>How long an unexplained increase may wait for its justification (packets can arrive out of order).</summary>
	[Range(10, 600)]
	[DefaultValue(60)]
	public int GraceTicks { get; set; } = 60;

	/// <summary>Lifetime of a credit (pickup / chest withdrawal) waiting for the matching inventory change.</summary>
	[Range(60, 3600)]
	[DefaultValue(300)]
	public int CreditLifetimeTicks { get; set; } = 300;

	/// <summary>An item that left the inventory may come back without justification within this window (slot moves, loadout swaps).</summary>
	[Range(30, 3600)]
	[DefaultValue(300)]
	public int ReturnWindowTicks { get; set; } = 300;

	/// <summary>How long consumed items stay available as crafting ingredients / payment.</summary>
	[Range(60, 3600)]
	[DefaultValue(600)]
	public int DebitLifetimeTicks { get; set; } = 600;

	[Header("Rules")]
	[Range(5, 200)]
	[DefaultValue(60)]
	public int PickupRangeTiles { get; set; } = 60;

	[Range(5, 200)]
	[DefaultValue(40)]
	public int ContainerRangeTiles { get; set; } = 40;

	/// <summary>Fraction of each ingredient that must have been consumed to accept a craft (non alchemy recipes).</summary>
	[Range(0f, 1f)]
	[Increment(0.05f)]
	[DefaultValue(0.8f)]
	public float CraftIngredientRatio { get; set; } = 0.8f;

	/// <summary>Ticks a chest deposit may wait for the matching items to leave the player's inventory. Unbacked units are moved out of the chest into quarantine.</summary>
	[Range(5, 120)]
	[DefaultValue(20)]
	public int DepositGraceTicks { get; set; } = 20;

	/// <summary>A crafted item is only accepted if the player is (or was, see below) next to the recipe's crafting stations.</summary>
	[DefaultValue(true)]
	public bool RequireCraftingStation { get; set; } = true;

	/// <summary>Stations near any position the player had in the last N seconds count (the player may move right after crafting).</summary>
	[Range(1, 30)]
	[DefaultValue(3)]
	public int StationHistorySeconds { get; set; } = 3;

	/// <summary>Carrying any of these items skips the station check (mod items that act as portable crafting stations). Magic Storage's Portable Crafting Access is included automatically.</summary>
	public List<ItemDefinition> CraftingStationExemptItems { get; set; } = new();

	[Range(1, 100)]
	[DefaultValue(10)]
	public int FishingMaxStack { get; set; } = 10;

	/// <summary>Coins (in copper) a player may receive while talking to the Tax Collector, per visit.</summary>
	[Range(0, 100_000_000)]
	[DefaultValue(1_000_000)]
	public int TaxCollectorMaxCopper { get; set; } = 1_000_000;

	[Header("Punishment")]
	/// <summary>After a detection, the player's chest deposits, world drops and display placements are blocked for this long, so the item cannot be laundered.</summary>
	[Range(0, 120)]
	[DefaultValue(10)]
	public int LockdownSeconds { get; set; } = 10;

	/// <summary>Ticks to wait for the client to apply a correction before resending it.</summary>
	[Range(30, 1200)]
	[DefaultValue(180)]
	public int CorrectionTimeoutTicks { get; set; } = 180;

	/// <summary>Kick the player when it ignores this many corrections in a row (0 = never).</summary>
	[Range(0, 50)]
	[DefaultValue(3)]
	public int KickAfterIgnoredCorrections { get; set; } = 3;

	/// <summary>Kick the player after this many detections inside the window below (0 = never).</summary>
	[Range(0, 100)]
	[DefaultValue(5)]
	public int KickAfterViolations { get; set; } = 5;

	[Range(1, 120)]
	[DefaultValue(10)]
	public int ViolationWindowMinutes { get; set; } = 10;

	[Header("ScannerHeartbeat")]
	/// <summary>Kick clients that stop sending the scanner heartbeat (scanner removed or client modified).</summary>
	[DefaultValue(true)]
	public bool RequireScannerHeartbeat { get; set; } = true;

	[Range(20, 600)]
	[DefaultValue(60)]
	public int ScannerHeartbeatTimeoutSeconds { get; set; } = 60;

	[Header("Exemptions")]
	/// <summary>Journey mode can duplicate items client-side, which cannot be validated.</summary>
	[DefaultValue(true)]
	public bool ExemptJourneyMode { get; set; } = true;

	public List<string> ExemptPlayerNames { get; set; } = new();

	/// <summary>Items that are never checked (use it for modded items that are given directly to the inventory).</summary>
	public List<ItemDefinition> IgnoredItems { get; set; } = new();
}

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// Client half: while connected to a multiplayer server, looks for Cheat Engine in a background thread.
/// If found, it reports to the server (which logs and kicks) and closes the game.
/// It also sends a periodic heartbeat so the server knows the scanner is running.
///
/// Only runs in multiplayer: tModLoader leaves server mods enabled after joining, and closing the
/// game in single player would punish people for things that are not our business.
/// </summary>
public sealed class CheatEngineScanner : ModSystem
{
	private const int ScanIntervalTicks = 300;      // 5 s
	private const int HeartbeatIntervalTicks = 600; // 10 s
	private const int ExitDelayMs = 1500;           // let the report reach the server
	private const int ForceExitMs = 5000;           // then force the process down if the normal exit did not finish

	/// <summary>Process names (lowercase, without .exe) used by Cheat Engine builds: cheatengine-x86_64, cheatengine-i386, cheatengine-x86_64-SSE4-AVX2...</summary>
	private static readonly string[] ProcessNameMarkers = { "cheatengine", "cheat engine" };

	/// <summary>Window title survives renaming the executable.</summary>
	private static readonly string[] WindowTitleMarkers = { "cheat engine" };

	/// <summary>DLLs Cheat Engine injects into the target (this game) when it attaches its debugger, speedhack or Lua client.</summary>
	private static readonly string[] InjectedModuleMarkers = { "vehdebug", "speedhack-", "allochook-", "luaclient-", "dbk32", "dbk64" };

	private uint ticks;
	private Task<string> runningScan;
	private string detection;
	private static int closing; // 0/1, set once a detection schedules the exit

	public override void OnWorldLoad() => Reset();

	public override void OnWorldUnload() => Reset();

	private void Reset()
	{
		ticks = 0;
		runningScan = null;
		detection = null;
		// "closing" is deliberately NOT reset: being kicked unloads the world, and the exit must still happen.
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu)
			return;

		ticks++;

		if (closing != 0)
			return;

		if (ticks % HeartbeatIntervalTicks == 0)
			SendHeartbeat();

		// The host can turn the scanner off (e.g. to use Cheat Engine as server owner). The value comes from
		// the ServerSide config, which tModLoader syncs from the server to every client.
		bool enabled = ModContent.GetInstance<AntiCheatConfig>().CheatEngineScannerEnabled;

		if (runningScan != null && runningScan.IsCompleted) {
			string found = runningScan.IsFaulted ? null : runningScan.Result;
			runningScan = null;
			if (found != null && enabled) // discard a scan that finished after the scanner was turned off
				OnDetected(found);
		}
		else if (!enabled) {
			return;
		}
		else if (runningScan == null && ticks % ScanIntervalTicks == 0) {
			runningScan = Task.Run(Scan); // process enumeration is slow; never on the game thread
		}
	}

	private void OnDetected(string what)
	{
		detection = what;
		Mod.Logger.Warn($"Cheat Engine detected: {what}");

		ModPacket packet = Mod.GetPacket();
		packet.Write((byte)PacketType.CheatEngineDetected);
		packet.Write(what);
		packet.Send();

		Main.NewText(Language.GetTextValue("Mods.EasyAntiCheatEngine.Messages.CheatEngineDetected", what), Color.Red);
		ScheduleExit();
	}

	/// <summary>
	/// Closes the game on a timer of its own. Found in testing: the server kicks the player as soon as the report
	/// arrives, the client drops to the main menu (where in-world updates stop) and unloading the world reset the
	/// old tick countdown, so the game never closed. A background timer survives both.
	/// </summary>
	private void ScheduleExit()
	{
		if (Interlocked.Exchange(ref closing, 1) != 0)
			return;
		string what = detection;
		var logger = Mod.Logger;
		Task.Run(async () => {
			await Task.Delay(ExitDelayMs); // let the report reach the server
			logger.Warn($"Closing the game: Cheat Engine detected ({what})");
			Main.QueueMainThreadAction(() => {
				try {
					Netplay.Disconnect = true;
					Main.instance.Exit();
				}
				catch {
					Environment.Exit(0);
				}
			});
			await Task.Delay(ForceExitMs); // if the normal exit did not happen, force it
			Environment.Exit(0);
		});
	}

	private void SendHeartbeat()
	{
		ModPacket packet = Mod.GetPacket();
		packet.Write((byte)PacketType.ScannerHeartbeat);
		packet.Send();
	}

	/// <summary>Returns a description of what was found, or null.</summary>
	private static string Scan()
	{
		// 1) Cheat Engine attached to us: its helper DLLs are loaded in our own process.
		try {
			foreach (ProcessModule module in Process.GetCurrentProcess().Modules) {
				string name = module.ModuleName?.ToLowerInvariant() ?? "";
				if (Contains(name, InjectedModuleMarkers))
					return $"módulo inyectado {module.ModuleName}";
			}
		}
		catch {
			// module enumeration can fail on some platforms; keep going
		}

		// 2) Cheat Engine running anywhere on the machine.
		foreach (Process process in Process.GetProcesses()) {
			try {
				string name = process.ProcessName.ToLowerInvariant();
				if (Contains(name, ProcessNameMarkers))
					return $"proceso {process.ProcessName}.exe (pid {process.Id})";

				string title = process.MainWindowTitle;
				if (!string.IsNullOrEmpty(title) && Contains(title.ToLowerInvariant(), WindowTitleMarkers))
					return $"ventana '{title}' (proceso {process.ProcessName}, pid {process.Id})";
			}
			catch {
				// process exited or access denied
			}
			finally {
				process.Dispose();
			}
		}
		return null;
	}

	private static bool Contains(string haystack, string[] markers)
	{
		foreach (string m in markers)
			if (haystack.Contains(m, StringComparison.Ordinal))
				return true;
		return false;
	}
}

/// <summary>Server half: logs/kicks on reported detections and kicks clients whose scanner went silent.</summary>
public sealed class CheatEngineScannerServer : ModSystem
{
	private readonly long[] lastHeartbeat = new long[Main.maxPlayers];
	private readonly string[] trackedName = new string[Main.maxPlayers];

	public void OnHeartbeat(int whoAmI)
	{
		if (whoAmI >= 0 && whoAmI < Main.maxPlayers)
			lastHeartbeat[whoAmI] = Main.GameUpdateCount;
	}

	public void OnDetection(int whoAmI, string what)
	{
		if (whoAmI < 0 || whoAmI >= Main.maxPlayers || !Main.player[whoAmI].active)
			return;
		ViolationLog.Write("CHEAT ENGINE", $"{ViolationLog.DescribePlayer(whoAmI)}: {what}. Juego del cliente cerrado y jugador expulsado.");
		NetMessage.BootPlayer(whoAmI, NetworkText.FromKey("Mods.EasyAntiCheatEngine.Kick.CheatEngine"));
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.Server)
			return;
		AntiCheatConfig cfg = ModContent.GetInstance<AntiCheatConfig>();
		long now = Main.GameUpdateCount;

		for (int i = 0; i < Main.maxPlayers; i++) {
			Player p = Main.player[i];
			RemoteClient client = Netplay.Clients[i];
			if (p == null || !p.active || client == null || !client.IsActive || client.State != 10) {
				trackedName[i] = null;
				continue;
			}
			if (trackedName[i] != p.name) {
				// New player: give it the full timeout before expecting the first heartbeat.
				trackedName[i] = p.name;
				lastHeartbeat[i] = now;
				continue;
			}
			if (!cfg.CheatEngineScannerEnabled || !cfg.RequireScannerHeartbeat) {
				lastHeartbeat[i] = now; // scanner off: nothing to expect; full timeout again when it is turned back on
				continue;
			}
			if (now - lastHeartbeat[i] > cfg.ScannerHeartbeatTimeoutSeconds * 60L) {
				ViolationLog.Write("EXPULSION", $"{ViolationLog.DescribePlayer(i)} expulsado: el escáner anti Cheat Engine no responde (cliente modificado o mod deshabilitado).");
				NetMessage.BootPlayer(i, NetworkText.FromKey("Mods.EasyAntiCheatEngine.Kick.ScannerSilent"));
				trackedName[i] = null;
			}
		}
	}
}

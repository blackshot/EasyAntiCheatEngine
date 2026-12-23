using System;
using System.IO;
using Terraria;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>Writes detections to &lt;tModLoader save folder&gt;/AntiCheatEngine/Logs/yyyy-MM-dd.log on the server.</summary>
public static class ViolationLog
{
	private static readonly object Sync = new();

	/// <summary>When set (during the self-test), lines go here instead of the log file.</summary>
	internal static System.Collections.Generic.List<string> Capture;

	public static string Folder => Path.Combine(Main.SavePath, "AntiCheatEngine", "Logs");

	public static void Write(string category, string message)
	{
		string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{Main.worldName}] [{category}] {message}";
		if (Capture != null) {
			Capture.Add(line); // self-test: keep test noise out of the real log
			return;
		}
		try {
			lock (Sync) {
				Directory.CreateDirectory(Folder);
				File.AppendAllText(Path.Combine(Folder, $"{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine);
			}
		}
		catch (Exception e) {
			ModContent.GetInstance<EasyAntiCheatEngine>().Logger.Error("Could not write anti-cheat log", e);
		}
		ModContent.GetInstance<EasyAntiCheatEngine>().Logger.Info(line);
	}

	public static string DescribePlayer(int whoAmI)
	{
		Player p = Main.player[whoAmI];
		string address = "?";
		try {
			address = Netplay.Clients[whoAmI].Socket?.GetRemoteAddress()?.ToString() ?? "?";
		}
		catch {
			// socket may already be closed
		}
		return $"'{p.name}' (slot {whoAmI}, {address})";
	}
}

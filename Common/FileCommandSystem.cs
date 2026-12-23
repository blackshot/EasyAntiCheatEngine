using System;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine.Common;

/// <summary>
/// File console for the anti-cheat commands, for servers whose console is not reachable (hosting panels,
/// servers started in the background).
///
/// Write one or more lines into &lt;tModLoader save folder&gt;/AntiCheatEngine/command.txt: "anticheat ..." commands or
/// any normal server console command (save, exit, kick, say...).
/// Within a second the server runs them, deletes the file and appends the replies to command-output.txt.
/// Only someone with access to the server's files can do this, i.e. the server owner.
/// </summary>
public sealed class FileCommandSystem : ModSystem
{
	private const int PollTicks = 60;

	private sealed class FileCaller : CommandCaller
	{
		private readonly string outputPath;

		public FileCaller(string outputPath) => this.outputPath = outputPath;

		public CommandType CommandType => CommandType.Console;
		public Player Player => null;

		public void Reply(string text, Color color = default)
		{
			string line = $"[{DateTime.Now:HH:mm:ss}] {text}";
			try {
				File.AppendAllText(outputPath, line + Environment.NewLine);
			}
			catch {
				// output file locked: the line still goes to the tModLoader log
			}
			Console.WriteLine(text);
			ModContent.GetInstance<EasyAntiCheatEngine>().Logger.Info("[command.txt] " + text);
		}
	}

	private static string Folder => Path.Combine(Main.SavePath, "AntiCheatEngine");

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.Server || Main.GameUpdateCount % PollTicks != 0)
			return;

		string input = Path.Combine(Folder, "command.txt");
		if (!File.Exists(input))
			return;

		// Wait until someone is fully in the world, so commands that target players can find them.
		if (!Netplay.Clients.Any(c => c != null && c.IsActive && c.State == 10))
			return;

		string[] lines;
		try {
			lines = File.ReadAllLines(input);
			File.Delete(input);
		}
		catch {
			return; // still being written; try again next poll
		}

		var caller = new FileCaller(Path.Combine(Folder, "command-output.txt"));
		foreach (string raw in lines) {
			string line = raw.Trim();
			if (line.Length == 0)
				continue;
			string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (!parts[0].Equals("anticheat", StringComparison.OrdinalIgnoreCase)) {
				// Any other line is a normal server console command (save, exit, kick, say...).
				// Use "exit" to restart safely: it saves the world and disconnects players normally
				// (server-side character mods such as SSC save on that disconnect).
				caller.Reply("> " + line);
				Main.ExecuteCommand(line, caller);
				continue;
			}
			caller.Reply("> " + line);
			string[] args = parts.Skip(1).Select(a => a.ToLowerInvariant()).ToArray();
			ModContent.GetInstance<AntiCheatCommand>().Action(caller, line, args);
		}
	}
}

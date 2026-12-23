using System;
using System.IO;
using EasyAntiCheatEngine.Common;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace EasyAntiCheatEngine;

public class EasyAntiCheatEngine : Mod
{
	/// <summary>
	/// Cross-mod API (server side). Lets mods that put items straight into a player's inventory declare it as legitimate:
	/// <code>
	/// ModLoader.GetMod("EasyAntiCheatEngine")?.Call("GrantCredit", playerWhoAmI, itemType, stack, prefix, "MyMod: quest reward");
	/// </code>
	/// prefix and reason are optional. Returns true if the call was understood.
	/// </summary>
	public override object Call(params object[] args)
	{
		try {
			if (args.Length >= 3 && args[0] is string name && name == "GrantCredit") {
				int player = Convert.ToInt32(args[1]);
				int type = Convert.ToInt32(args[2]);
				long stack = args.Length > 3 ? Convert.ToInt64(args[3]) : 1;
				int prefix = args.Length > 4 ? Convert.ToInt32(args[4]) : 0;
				string reason = args.Length > 5 ? args[5]?.ToString() : "Mod.Call";
				ModContent.GetInstance<AntiCheatSystem>().GrantCredit(player, type, prefix, stack, reason ?? "Mod.Call");
				return true;
			}
		}
		catch (Exception e) {
			Logger.Warn("Bad Mod.Call: " + e.Message);
		}
		return false;
	}

	public override void HandlePacket(BinaryReader reader, int whoAmI)
	{
		var type = (PacketType)reader.ReadByte();
		switch (type) {
			case PacketType.Correction:
				// Only the server may correct inventories; a client sending this is ignored.
				if (Main.netMode == NetmodeID.MultiplayerClient)
					ClientCorrection.Receive(reader);
				break;
			case PacketType.CheatEngineDetected: {
				string what = reader.ReadString();
				if (Main.netMode == NetmodeID.Server)
					ModContent.GetInstance<CheatEngineScannerServer>().OnDetection(whoAmI, what);
				break;
			}
			case PacketType.InventoryFull:
				InventoryMirror.ReceiveState(reader, whoAmI, full: true, this);
				break;
			case PacketType.InventoryDiff:
				InventoryMirror.ReceiveState(reader, whoAmI, full: false, this);
				break;
			case PacketType.InventoryChecksum:
				InventoryMirror.ReceiveChecksum(reader, whoAmI, this);
				break;
			case PacketType.InventoryResyncRequest:
				InventoryMirror.ReceiveResyncRequest();
				break;
			case PacketType.ScannerHeartbeat:
				if (Main.netMode == NetmodeID.Server)
					ModContent.GetInstance<CheatEngineScannerServer>().OnHeartbeat(whoAmI);
				break;
			default:
				Logger.Warn($"Unknown packet {type} from {whoAmI}");
				break;
		}
	}
}

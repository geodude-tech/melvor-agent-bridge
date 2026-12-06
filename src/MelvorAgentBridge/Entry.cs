using System;
using System.Runtime.InteropServices;

namespace GodotPlugins.Game;

// Godot calls "GodotPlugins.Game.Main.InitializeFromGameProject" (native entry point
// "godotsharp_game_main_init") in the assembly named by dotnet/project/assembly_name.
// override.cfg points that name at MelvorAgentBridge, so Godot calls this instead of the game's own copy.
// No Godot or game type may appear in this class: they cannot be resolved until Bootstrap installs its resolver.
// The return type is godot_bool, which is one byte.
internal static class Main
{
    [UnmanagedCallersOnly(EntryPoint = "godotsharp_game_main_init")]
    private static byte InitializeFromGameProject(nint godotDllHandle, nint outManagedCallbacks, nint unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        try
        {
            return MelvorAgentBridge.Bootstrap.Run(godotDllHandle, outManagedCallbacks, unmanagedCallbacks, unmanagedCallbacksSize) ? (byte)1 : (byte)0;
        }
        catch (Exception e)
        {
            MelvorAgentBridge.Log.Write("STARTUP ERROR: " + e);
            return 0;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace MelvorAgentBridge;

/// <summary>Starts the game exactly as its own generated entry point would, then schedules the bridge.</summary>
internal static class Bootstrap
{
    public const string GameAssemblyName = "GamesByMalcs.Melvor2";
    public const string GameDataDirName = "data_GamesByMalcs.Melvor2_linuxbsd_x86_64";

    public static string SelfDir = "", GameRoot = "", GameDataDir = "";
    static AssemblyLoadContext? s_alc;
    static readonly List<string> ProbeDirs = new();

    public static string Version =>
        typeof(Bootstrap).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    // No Godot or game types in this method.
    public static bool Run(nint godotDllHandle, nint outManagedCallbacks, nint unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        Assembly self = typeof(Bootstrap).Assembly;
        SelfDir = Path.GetDirectoryName(Path.GetFullPath(self.Location))!;
        GameRoot = Path.GetDirectoryName(SelfDir)!;
        BridgeConfig.Load();
        Log.StartSession(BridgeConfig.Current.LogPath);
        Log.Write($"melvor-agent-bridge {Version} starting (.NET {Environment.Version})");

        GameDataDir = Path.Combine(GameRoot, GameDataDirName);
        if (!File.Exists(Path.Combine(GameDataDir, GameAssemblyName + ".dll")))
        {
            Log.Write($"Game assembly not found in {GameDataDir}; cannot start the game.");
            return false;   // Godot reports the failure; uninstalling the two items restores the game.
        }

        s_alc = AssemblyLoadContext.GetLoadContext(self)!;
        ProbeDirs.Add(GameDataDir);
        s_alc.Resolving += Resolve;

        // The game must start even if anything about the bridge fails.
        StartGame(godotDllHandle, outManagedCallbacks, unmanagedCallbacks, unmanagedCallbacksSize);
        Log.Write("Game started through its own assembly.");
        try { ScheduleBridge(); }
        catch (Exception e) { Log.Write("Bridge not scheduled (game unaffected): " + e); }
        return true;
    }

    // The same four calls Godot generates as GodotPlugins.Game.Main for every C# project, with the game's
    // own assembly registered as the one that holds the scripts.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StartGame(nint godotDllHandle, nint outManagedCallbacks, nint unmanagedCallbacks, int unmanagedCallbacksSize)
    {
        // Godot 4.8 order: native funcs first, then the new marshaling setup, then the DllImport resolver.
        Godot.NativeInterop.NativeFuncs.Initialize(unmanagedCallbacks, unmanagedCallbacksSize);
        Godot.NativeInterop.Marshaling.Initialize();
        DllImportResolver resolver = new Godot.NativeInterop.GodotDllImportResolver(godotDllHandle).OnResolveDllImport;
        NativeLibrary.SetDllImportResolver(typeof(Godot.GodotObject).Assembly, resolver);
        Godot.Bridge.ManagedCallbacks.Create(outManagedCallbacks);
        Godot.Bridge.ScriptManagerBridge.LookupScriptsInAssembly(typeof(GamesByMalcs.Melvor2.Game).Assembly);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ScheduleBridge() => Godot.Callable.From(BridgeHost.Start).CallDeferred();

    static Assembly? Resolve(AssemblyLoadContext ctx, AssemblyName name)
    {
        try
        {
            foreach (string dir in ProbeDirs)
            {
                string path = Path.Combine(dir, name.Name + ".dll");
                if (File.Exists(path)) return ctx.LoadFromAssemblyPath(path);
            }
        }
        catch (Exception e) { Log.Write($"Resolve {name.Name} failed: {e.Message}"); }
        return null;
    }
}

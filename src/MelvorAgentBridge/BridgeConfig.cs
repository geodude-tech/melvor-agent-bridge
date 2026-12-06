using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MelvorAgentBridge;

/// <summary>
/// Settings from a local JSON file; no paths, ids or secrets are compiled in.
/// File: $MELVOR_AGENT_CONFIG, else ${XDG_CONFIG_HOME:-~/.config}/melvor-agent/config.json.
/// Every key is optional. "~/" at the start of a path means $HOME.
/// </summary>
public sealed class BridgeConfig
{
    public string SocketPath { get; init; } = "";
    public string LogPath { get; init; } = "";
    public string? ExpectedGameSha256 { get; init; }
    public IReadOnlyList<string> KillSwitchFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> KeyItems { get; init; } = Array.Empty<string>();
    public string ConfigPath { get; init; } = "";
    public string? LoadError { get; init; }

    public static BridgeConfig Current { get; private set; } = Defaults("", null);

    static string Home => Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Xdg(string var, string fallback)
    {
        string? v = Environment.GetEnvironmentVariable(var);
        return string.IsNullOrEmpty(v) ? Path.Combine(Home, fallback) : v;
    }
    public static string ConfigDir => Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "melvor-agent");
    // Not $XDG_RUNTIME_DIR: under Steam's pressure-vessel container that is a private tmpfs the host cannot see,
    // while $HOME is shared. See README "Transport".
    public static string StateDir => Path.Combine(Xdg("XDG_STATE_HOME", ".local/state"), "melvor-agent");

    static string Expand(string p) => p.StartsWith("~/") ? Path.Combine(Home, p[2..]) : p;

    static BridgeConfig Defaults(string configPath, string? error) => new()
    {
        SocketPath = Path.Combine(StateDir, "melvor-agent.sock"),
        LogPath = Path.Combine(StateDir, "bridge.log"),
        KillSwitchFiles = new[] { Path.Combine(ConfigDir, "disabled") },
        ConfigPath = configPath,
        LoadError = error,
    };

    public static void Load()
    {
        string path = Environment.GetEnvironmentVariable("MELVOR_AGENT_CONFIG") is { Length: > 0 } p ? p : Path.Combine(ConfigDir, "config.json");
        try
        {
            BridgeConfig d = Defaults(path, null);
            if (!File.Exists(path)) { Current = d; return; }
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement r = doc.RootElement;
            string Str(string k, string def) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? Expand(v.GetString()!) : def;
            List<string> List(string k, IReadOnlyList<string> def, bool paths)
            {
                if (!r.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array) return new List<string>(def);
                var l = new List<string>();
                foreach (var e in v.EnumerateArray()) if (e.ValueKind == JsonValueKind.String) l.Add(paths ? Expand(e.GetString()!) : e.GetString()!);
                return l;
            }
            Current = new BridgeConfig
            {
                SocketPath = Environment.GetEnvironmentVariable("MELVOR_AGENT_SOCKET") is { Length: > 0 } s ? s : Str("socket_path", d.SocketPath),
                LogPath = Str("log_path", d.LogPath),
                ExpectedGameSha256 = r.TryGetProperty("expected_game_sha256", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString()!.Trim().ToLowerInvariant() : null,
                KillSwitchFiles = List("kill_switch_files", d.KillSwitchFiles, true),
                KeyItems = List("key_items", Array.Empty<string>(), false),
                ConfigPath = path,
            };
        }
        catch (Exception e)
        {
            // A broken config never stops the game; the bridge then fails closed (no expected hash).
            Current = Defaults(path, e.Message);
        }
    }
}

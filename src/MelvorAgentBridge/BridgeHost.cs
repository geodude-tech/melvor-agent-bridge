using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Godot;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core;

namespace MelvorAgentBridge;

/// <summary>
/// Wires the bridge together. Phase 1 is read-only: /health, /state, /events. There is no write path in this
/// assembly at all (see docs/phase3-actions.md for the planned allowlist). Nothing here may crash or block
/// the game: every entry point catches everything, and the frame handler switches itself off if it keeps failing.
/// </summary>
public static class BridgeHost
{
    public const string ModName = "melvor-agent-bridge";
    public static volatile string GameVersion = "unknown";
    static volatile bool s_gameLoaded, s_paused;
    static SceneTree? s_tree;
    static ulong s_lastTickMs;
    static int s_failures;
    static bool s_frameHooked;

    /// <summary>Runs once, deferred to the first main-loop iteration (the scene tree exists then).</summary>
    public static void Start()
    {
        try
        {
            s_tree = (SceneTree)Engine.GetMainLoop();
            try { GameVersion = $"{Constants.GameVersion}-{Constants.GameSubversion}".TrimEnd('-'); } catch { }
            s_tree.ProcessFrame += OnFrame;
            s_frameHooked = true;
            var t = new Thread(StartServer) { IsBackground = true, Name = "melvor-agent-bridge start" };
            t.Start();
            Log.Write($"Bridge started; game version {GameVersion}.");
        }
        catch (Exception e) { Log.Write("Bridge start failed (game unaffected): " + e); }
    }

    static void StartServer()
    {
        try
        {
            VersionGate.Check(Path.Combine(Bootstrap.GameDataDir, Bootstrap.GameAssemblyName + ".dll"), BridgeConfig.Current.ExpectedGameSha256);
            Log.Write($"Version gate: {(VersionGate.Ok ? "ok" : "CLOSED")} ({VersionGate.Reason}); game sha256 {VersionGate.Actual}");
            new UnixHttpServer(BridgeConfig.Current.SocketPath, Handle).Start();
        }
        catch (Exception e) { Log.Write("Server thread failed (game unaffected): " + e); }
    }

    static void OnFrame()
    {
        try
        {
            SceneTree tree = s_tree!;
            bool paused = tree.Paused;
            s_paused = paused;
            FramePump.Pump(paused);
            ulong now = Time.GetTicksMsec();
            if (now - s_lastTickMs >= 1000 && !paused)
            {
                s_lastTickMs = now;
                Game? g = GameLocator.Current(tree);
                s_gameLoaded = g != null;
                if (VersionGate.Ok && !EventFeed.IsAttachedTo(g)) EventFeed.Attach(g);
            }
            s_failures = 0;
        }
        catch (Exception e)
        {
            if (++s_failures == 1 || s_failures % 50 == 0) Log.Write("frame: " + e.Message);
            if (s_failures >= 300 && s_frameHooked)
            {
                try { s_tree!.ProcessFrame -= OnFrame; s_frameHooked = false; Log.Write("Frame handler switched off after repeated errors."); } catch { }
            }
        }
    }

    static bool KillSwitchEngaged(out List<string> present)
    {
        present = BridgeConfig.Current.KillSwitchFiles.Where(f => { try { return File.Exists(f); } catch { return false; } }).ToList();
        return present.Count > 0;
    }

    // Runs on a server worker thread. Only /state touches the game, and only through FramePump.
    static (int, byte[]) Handle(string path, string query)
    {
        try
        {
            var q = ParseQuery(query);
            if (path == "/health") return (200, Health());
            if (!VersionGate.Ok) return (409, Json.Error("version gate closed", VersionGate.Reason));
            switch (path)
            {
                case "/state":
                {
                    if (s_paused) return (503, Json.Error("game is computing offline progress; try again shortly"));
                    var fields = new HashSet<string>((q.TryGetValue("fields", out string? f) ? f : "summary").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    var unknown = fields.Where(x => !StateReader.KnownFields.Contains(x)).ToList();
                    if (unknown.Count > 0) return (400, Json.Error("unknown fields: " + string.Join(",", unknown) + "; known: " + string.Join(",", StateReader.KnownFields)));
                    var (outcome, body) = FramePump.Run(() =>
                    {
                        Game? g = GameLocator.Current(s_tree!);
                        return g == null ? Json.Error("no character open") : StateReader.Build(g, fields);
                    }, 3000);
                    return outcome switch
                    {
                        FramePump.Outcome.Ok => (200, body!),
                        FramePump.Outcome.Paused => (503, Json.Error("game is computing offline progress; try again shortly")),
                        FramePump.Outcome.Busy => (503, Json.Error("busy")),
                        FramePump.Outcome.Timeout => (504, Json.Error("main thread did not answer in 3 s")),
                        _ => (500, Json.Error("read failed; see bridge.log")),
                    };
                }
                case "/events":
                {
                    long since = q.TryGetValue("since", out string? s) && long.TryParse(s, out long v) ? v : 0;
                    int max = q.TryGetValue("max", out string? m) && int.TryParse(m, out int mm) ? Math.Clamp(mm, 1, 512) : 100;
                    return (200, EventFeed.Since(since, max));
                }
                default:
                    return (404, Json.Error("unknown path; this version has GET /health, /state, /events"));
            }
        }
        catch (Exception e)
        {
            Log.Write("request failed: " + e.Message);
            return (500, Json.Error("internal error; see bridge.log"));
        }
    }

    static byte[] Health()
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            bool killed = KillSwitchEngaged(out var present);
            w.WriteStartObject();
            w.WriteBoolean("ok", VersionGate.Ok);
            w.WriteString("mod", ModName);
            w.WriteString("mod_version", Bootstrap.Version);
            w.WriteString("game_version", GameVersion);
            w.WriteBoolean("game_loaded", s_gameLoaded);
            w.WriteBoolean("offline_computing", s_paused);
            w.WriteBoolean("frame_hook", s_frameHooked);
            w.WriteStartObject("version_gate");
            w.WriteBoolean("ok", VersionGate.Ok);
            w.WriteString("reason", VersionGate.Reason);
            w.WriteString("game_sha256", VersionGate.Actual);
            w.WriteString("expected_sha256", BridgeConfig.Current.ExpectedGameSha256);
            w.WriteEndObject();
            w.WriteString("writes", "not_built");   // phase 1 has no write code at all
            w.WriteStartObject("kill_switch");
            w.WriteBoolean("engaged", killed);
            w.WriteStartArray("files");
            foreach (string f in BridgeConfig.Current.KillSwitchFiles) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteString("config", BridgeConfig.Current.ConfigPath);
            if (BridgeConfig.Current.LoadError != null) w.WriteString("config_error", BridgeConfig.Current.LoadError);
            w.WriteString("log", Log.FilePath);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>();
        foreach (string kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            string k = Uri.UnescapeDataString(eq < 0 ? kv : kv[..eq]);
            string v = eq < 0 ? "" : Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' '));
            d[k] = v;
        }
        return d;
    }
}

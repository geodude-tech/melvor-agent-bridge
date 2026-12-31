using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Godot;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core;
using MelvorAgentBridge.Writes;

namespace MelvorAgentBridge;

/// <summary>
/// Wires the bridge together. Reads: GET /health, /state, /events. Writes (phase 3): six allowlisted POST
/// endpoints in Writes/, dry run by default, audited, one per frame (see README "Writes"). Nothing here may crash or
/// block the game: every entry point catches everything, and the frame handler switches itself off if it keeps failing.
/// </summary>
public static class BridgeHost
{
    public const string ModName = "melvor-agent-bridge";
    /// <summary>Bumped when /state fields change. 2 adds active[].runout and state_schema.</summary>
    public const int StateSchema = 2;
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
            FramePump.PumpWrites(paused);
            if (!paused && StopAfter.HasPending)
                StopAfter.Tick(() => GameLocator.Current(tree), () => KillSwitchEngaged(out _), () => VersionGate.Ok);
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

    static WriteDispatcher? s_writes;
    static readonly object s_writesGate = new();

    /// <summary>Built on first use from the current config (tests call ResetWrites after changing it).</summary>
    internal static WriteDispatcher Writes
    {
        get
        {
            lock (s_writesGate)
            {
                if (s_writes != null) return s_writes;
                var audit = new Audit(BridgeConfig.Current.AuditPath);
                StopAfter.Audit = audit;
                s_writes = new WriteDispatcher(GameWrites.All(), audit,
                    () => s_tree == null ? null : GameLocator.Current(s_tree),
                    job => FramePump.RunWrite(job, WriteDispatcher.WriteTimeoutMs, () => s_paused),
                    () => { KillSwitchEngaged(out var p); return p; },
                    () => (VersionGate.Ok, VersionGate.Reason));
                return s_writes;
            }
        }
    }
    internal static void ResetWrites() { lock (s_writesGate) s_writes = null; }

    static bool KillSwitchEngaged(out List<string> present)
    {
        present = BridgeConfig.Current.KillSwitchFiles.Where(f => { try { return File.Exists(f); } catch { return false; } }).ToList();
        return present.Count > 0;
    }

    // Runs on a server worker thread. Only /state and the writes touch the game, and only through FramePump.
    static (int, byte[]) Handle(string method, string path, string query, byte[] body)
    {
        try
        {
            if (method == "POST")
            {
                // The dispatcher checks (and audits) kill switch and version gate itself.
                if (Writes.Has(path)) return Writes.Handle(path, body);
                if (path is "/health" or "/state" or "/events") return (405, Json.Error("this path is GET only"));
                return Writes.Handle(path, body);   // audited 404 with the list of allowed writes
            }
            if (Writes.Has(path)) return (405, Json.Error("writes are POST with a JSON body (dry_run defaults to true)"));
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
                    var (outcome, stateBody) = FramePump.Run(() =>
                    {
                        Game? g = GameLocator.Current(s_tree!);
                        return g == null ? Json.Error("no character open") : StateReader.Build(g, fields);
                    }, 3000);
                    return outcome switch
                    {
                        FramePump.Outcome.Ok => (200, stateBody!),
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
                    return (404, Json.Error("unknown path; GET /health, /state, /events; POST " + string.Join(", ", Writes.Routes)));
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
            w.WriteNumber("state_schema", StateSchema);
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
            w.WriteString("writes", "allowlist");
            w.WriteStartArray("write_routes");
            foreach (string r in Writes.Routes) w.WriteStringValue("POST " + r);
            w.WriteEndArray();
            w.WriteString("audit", Writes.Audit.Path);
            w.WritePropertyName("stop_after_pending");
            Json.Value(w, StopAfter.Describe());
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

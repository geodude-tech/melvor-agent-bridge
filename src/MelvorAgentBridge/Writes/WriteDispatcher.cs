using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MelvorAgentBridge.Writes;

/// <summary>One allowlisted write. Prepare runs on the main thread and must not change the game.</summary>
public interface IWriteEndpoint
{
    string Route { get; }
    /// <summary>Body keys this endpoint accepts besides "dry_run". Anything else is a 400.</summary>
    IReadOnlyCollection<string> Fields { get; }
    Prepared Prepare(object game, JsonElement args);
}

public sealed class Prepared
{
    public required Decision Decision { get; init; }
    /// <summary>The game call(s), run only when the decision allows it and dry_run is false. Null for refusals and no-ops.</summary>
    public Func<Dictionary<string, object?>>? Apply { get; init; }
    /// <summary>Event recorded after a successful apply: (type, skill, target, qty).</summary>
    public Func<Dictionary<string, object?>, (string Type, string? Skill, string? Target, long? Qty)?>? Event { get; init; }
}

/// <summary>
/// The write path. No game types here, so it is tested without the game. Order for every POST:
/// route allowlist -> strict JSON args -> kill switch (423) -> version gate (409) -> queue for the main thread
/// (one write per frame, held during offline progress) -> character open -> endpoint checks (Decision) ->
/// dry run stops here -> kill switch again -> audit "intent" (no audit, no write) -> game call -> audit "result".
/// Every call is audited, whatever the outcome. dry_run defaults to TRUE: a real write needs "dry_run": false.
/// </summary>
public sealed class WriteDispatcher
{
    public const int WriteTimeoutMs = 5000;
    readonly Dictionary<string, IWriteEndpoint> _routes;
    readonly Func<object?> _game;
    readonly Func<Func<byte[]>, (FramePump.Outcome, byte[]?)> _runOnMain;
    readonly Func<IReadOnlyList<string>> _killSwitch;
    readonly Func<(bool Ok, string Reason)> _gate;
    public Audit Audit { get; }
    public IReadOnlyCollection<string> Routes => _routes.Keys;

    public WriteDispatcher(IEnumerable<IWriteEndpoint> endpoints, Audit audit, Func<object?> gameOnMainThread,
        Func<Func<byte[]>, (FramePump.Outcome, byte[]?)> runOnMain, Func<IReadOnlyList<string>> killSwitchPresent, Func<(bool, string)> gate)
    {
        _routes = endpoints.ToDictionary(e => e.Route, StringComparer.Ordinal);
        Audit = audit; _game = gameOnMainThread; _runOnMain = runOnMain; _killSwitch = killSwitchPresent; _gate = gate;
    }

    public bool Has(string path) => _routes.ContainsKey(path);

    public (int, byte[]) Handle(string path, byte[] body)
    {
        long id = Audit.NextId();
        if (!_routes.TryGetValue(path, out IWriteEndpoint? ep))
        {
            Audit.Append(id, "refused", path, null, true, 404, w => w.WriteString("rule", "unknown_route"));
            return Answer(404, id, path, true, null, "unknown_route", "no such write; allowed: " + string.Join(", ", _routes.Keys));
        }

        JsonElement args;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body.Length == 0 ? "{}"u8.ToArray() : body);
            args = doc.RootElement.Clone();
        }
        catch (JsonException e) { return Refused(id, path, null, true, 400, "args", "body is not JSON: " + e.Message); }
        if (args.ValueKind != JsonValueKind.Object) return Refused(id, path, args, true, 400, "args", "body must be a JSON object");

        bool dry = true;
        if (args.TryGetProperty("dry_run", out JsonElement dr))
        {
            if (dr.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Refused(id, path, args, true, 400, "args", "dry_run must be true or false");
            dry = dr.GetBoolean();
        }
        var unknown = args.EnumerateObject().Select(p => p.Name).Where(n => n != "dry_run" && !ep.Fields.Contains(n)).ToList();
        if (unknown.Count > 0) return Refused(id, path, args, dry, 400, "args", "unknown fields: " + string.Join(", ", unknown) + "; allowed: " + string.Join(", ", ep.Fields.Append("dry_run")));

        var ks = _killSwitch();
        if (ks.Count > 0) return Refused(id, path, args, dry, 423, "kill_switch", "kill switch engaged: " + string.Join(", ", ks));
        var (gateOk, gateReason) = _gate();
        if (!gateOk) return Refused(id, path, args, dry, 409, "version_gate", "version gate closed: " + gateReason);

        var (outcome, answer) = _runOnMain(() => OnMainThread(id, path, ep, args, dry));
        return outcome switch
        {
            FramePump.Outcome.Ok => answer is { } a ? (StatusOf(a), a) : (500, Json.Error("no answer")),
            FramePump.Outcome.Busy => Refused(id, path, args, dry, 503, "busy", "too many writes queued; nothing applied"),
            FramePump.Outcome.Paused => Refused(id, path, args, dry, 503, "offline_progress", "the game is computing offline progress; the write was held, then cancelled; nothing applied"),
            FramePump.Outcome.Timeout => Refused(id, path, args, dry, 504, "timeout", "the main thread did not take the write in time; cancelled, nothing applied"),
            _ => Refused(id, path, args, dry, 500, "failed", "write failed; see bridge.log"),
        };
    }

    byte[] OnMainThread(long id, string path, IWriteEndpoint ep, JsonElement args, bool dry)
    {
        object? game = _game();
        if (game == null) return RefusedBytes(id, path, args, dry, 409, "no_character", "no character open");

        Prepared p;
        try { p = ep.Prepare(game, args); }
        catch (Exception e)
        {
            Log.Write($"write {path} check failed: {e}");
            return RefusedBytes(id, path, args, dry, 500, "check_failed", "checking the write failed (" + e.GetType().Name + "); nothing applied");
        }
        Decision d = p.Decision;
        if (!d.Ok) return RefusedBytes(id, path, args, dry, d.Code, d.Rule ?? "refused", d.Message ?? "refused", d);
        if (dry || d.NoOp || p.Apply == null)
        {
            string phase = dry ? "dry_run" : "noop";
            Audit.Append(id, phase, path, args, dry, 200, w => WriteDecision(w, d));
            return Answer(200, id, path, dry, d, null, d.Message, applied: false, noop: d.NoOp).Item2;
        }

        var ks = _killSwitch();   // the file may have appeared while the write was queued
        if (ks.Count > 0) return RefusedBytes(id, path, args, dry, 423, "kill_switch", "kill switch engaged: " + string.Join(", ", ks), d);
        if (!Audit.Append(id, "intent", path, args, false, 0, w => WriteDecision(w, d)))
            return Answer(500, id, path, false, d, "audit_unavailable", "the audit log cannot be written, so nothing was applied").Item2;

        Dictionary<string, object?> result;
        try { result = p.Apply(); }
        catch (Exception e)
        {
            Log.Write($"write {path} game call threw: {e}");
            Audit.Append(id, "result", path, null, false, 500, w => w.WriteString("error", e.GetType().Name + ": " + e.Message));
            return Answer(500, id, path, false, d, "game_call_threw", "the game call threw (" + e.GetType().Name + "); check /state").Item2;
        }
        bool ok = result.TryGetValue("ok", out object? okv) && okv is true;
        int code = ok ? 200 : 422;
        Audit.Append(id, "result", path, null, false, code, w => { w.WritePropertyName("result"); Json.Value(w, result); });
        if (ok && p.Event?.Invoke(result) is { } ev) EventFeed.Record(ev.Type, ev.Skill, ev.Target, ev.Qty);
        return Answer(code, id, path, false, d, ok ? null : "game_refused", ok ? null : (result.TryGetValue("message", out object? m) ? m as string : "the game did not apply it"), applied: ok, result: result).Item2;
    }

    static void WriteDecision(System.Text.Json.Utf8JsonWriter w, Decision d)
    {
        if (d.Rule != null) w.WriteString("rule", d.Rule);
        if (d.Message != null) w.WriteString("message", d.Message);
        w.WritePropertyName("checks"); Json.Value(w, d.Checks);
        w.WritePropertyName("would"); Json.Value(w, d.Would);
    }

    (int, byte[]) Refused(long id, string path, JsonElement? args, bool dry, int code, string rule, string message)
        => (code, RefusedBytes(id, path, args, dry, code, rule, message));

    byte[] RefusedBytes(long id, string path, JsonElement? args, bool dry, int code, string rule, string message, Decision? d = null)
    {
        Audit.Append(id, "refused", path, args, dry, code, w =>
        {
            w.WriteString("rule", rule);
            w.WriteString("message", message);
            if (d != null) { w.WritePropertyName("checks"); Json.Value(w, d.Checks); w.WritePropertyName("would"); Json.Value(w, d.Would); }
        });
        return Answer(code, id, path, dry, d, rule, message).Item2;
    }

    // The HTTP status rides inside the answer as "code" so the main-thread job can hand it back.
    static int StatusOf(byte[] answer)
    {
        try { using var doc = JsonDocument.Parse(answer); return doc.RootElement.GetProperty("code").GetInt32(); } catch { return 500; }
    }

    static (int, byte[]) Answer(int code, long id, string path, bool dry, Decision? d, string? rule, string? message,
        bool applied = false, bool noop = false, Dictionary<string, object?>? result = null)
    {
        var o = new Dictionary<string, object?>
        {
            ["ok"] = code == 200,
            ["code"] = code,
            ["endpoint"] = path,
            ["dry_run"] = dry,
            ["applied"] = applied,
            ["noop"] = noop,
            ["audit_id"] = id,
        };
        if (rule != null) o["rule"] = rule;
        if (message != null) o["message"] = message;
        if (d != null) { o["checks"] = d.Checks; o["would"] = d.Would; }
        if (result != null) o["result"] = result;
        return (code, Json.Bytes(o));
    }
}

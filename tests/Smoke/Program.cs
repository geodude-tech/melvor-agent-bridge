using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MelvorAgentBridge;
using MelvorAgentBridge.Writes;
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

string root = args[0];
string tmp = Directory.CreateTempSubdirectory("mab-smoke").FullName;
string sock = Path.Combine(tmp, "state", "melvor-agent.sock");
string auditPath = Path.Combine(tmp, "state", "audit.jsonl");
string killFile = Path.Combine(tmp, "mod-disabled");
string gameDll = Path.Combine(root, "ref", "GamesByMalcs.Melvor2.dll");
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

(int code, string body) Curl(string method, string path, string? json = null)
{
    var psi = new ProcessStartInfo("curl") { RedirectStandardOutput = true };
    foreach (var a in new[] { "-s", "-m", "8", "-X", method, "-w", "\n%{http_code}", "--unix-socket", sock }) psi.ArgumentList.Add(a);
    if (json != null) { psi.ArgumentList.Add("-H"); psi.ArgumentList.Add("Content-Type: application/json"); psi.ArgumentList.Add("--data-binary"); psi.ArgumentList.Add(json); }
    psi.ArgumentList.Add("http://localhost" + path);
    var p = Process.Start(psi)!;
    string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
    int nl = o.LastIndexOf('\n');
    return (int.TryParse(o[(nl + 1)..], out int c) ? c : -1, nl < 0 ? "" : o[..nl]);
}
List<JsonElement> AuditLines(string path) => File.Exists(path)
    ? File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList() : new();
string Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.ToString() : "";

// ================================================================ config, transport, reads (phase 1 behaviour)
string cfg = Path.Combine(tmp, "config.json");
string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(gameDll))).ToLowerInvariant();
File.WriteAllText(cfg, JsonSerializer.Serialize(new Dictionary<string, object>
{
    ["socket_path"] = sock, ["expected_game_sha256"] = hash, ["log_path"] = $"{tmp}/bridge.log", ["kill_switch_files"] = new[] { killFile },
    ["audit_path"] = auditPath, ["shop_deny_ids"] = new[] { "SteelAxeHead" }, ["sell_deny_ids"] = new[] { "Feathers" },
}));
Environment.SetEnvironmentVariable("MELVOR_AGENT_CONFIG", cfg);
BridgeConfig.Load();
var C = BridgeConfig.Current;
Check(C.SocketPath == sock && C.ExpectedGameSha256 == hash && C.AuditPath == auditPath, "config file is read (socket path, expected hash, audit path)");
Check(C.ShopMaxGoldPerCall == 2_000_000 && C.ShopMaxQty == 1 && C.SellGearKeep.TryGetValue("AdamantDefender", out int dk) && dk == 1, "write defaults: 2,000,000 gp per buy, qty 1, keep 1 Adamant Defender");

Directory.CreateDirectory(Path.GetDirectoryName(sock)!);
Process.Start("python3", new[] { "-c", $"import socket; socket.socket(socket.AF_UNIX).bind('{sock}')" })!.WaitForExit();
bool staleThere = true; try { File.GetAttributes(sock); } catch { staleThere = false; }
Check(staleThere, "stale socket file present before start");

VersionGate.Check(gameDll, C.ExpectedGameSha256);
Check(VersionGate.Ok, "version gate opens when the hash matches");

var handle = (Func<string, string, string, byte[], (int, byte[])>)Delegate.CreateDelegate(typeof(Func<string, string, string, byte[], (int, byte[])>),
    typeof(BridgeHost).GetMethod("Handle", BindingFlags.NonPublic | BindingFlags.Static)!);
var server = new UnixHttpServer(sock, handle);
Check(server.Start(), "server starts and replaces the stale socket");
Check(File.GetUnixFileMode(sock) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "socket mode is 0600");
Check(File.GetUnixFileMode(Path.GetDirectoryName(sock)!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "socket directory mode is 0700");
Check(!new UnixHttpServer(sock, handle).Start(), "a second server refuses to steal a live socket");

var h = Curl("GET", "/health");
Check(h.code == 200 && h.body.Contains("\"ok\":true") && h.body.Contains("\"writes\":\"allowlist\"") && h.body.Contains("\"engaged\":false") && h.body.Contains("\"state_schema\":2"), "/health 200, gate ok, writes allowlist, kill switch off, state_schema 2");
foreach (var r in new[] { "/astrology/study", "/astrology/unlock", "/skill/start", "/skill/stop", "/shop/buy", "/bank/sell" })
    Check(h.body.Contains("\"POST " + r + "\""), $"/health lists POST {r}");
var ev = Curl("GET", "/events?since=0");
Check(ev.code == 200 && ev.body.Contains("\"events\":[]"), "/events answers from the ring buffer");
var sw = Stopwatch.StartNew();
var st = Curl("GET", "/state");
Check(st.code == 504 && sw.ElapsedMilliseconds < 5000, $"/state without a game main loop times out cleanly in {sw.ElapsedMilliseconds} ms ({st.code})");
Check(Curl("GET", "/state?fields=nope").code == 400, "/state rejects unknown fields");
Check(Curl("POST", "/state", "{}").code == 405, "POST /state is refused (GET only)");
Check(Curl("GET", "/astrology/study").code == 405, "GET on a write route is refused (POST only)");
Check(Curl("GET", "/action").code == 404 && Curl("POST", "/action", "{}").code == 404, "no generic /action endpoint (GET or POST)");
Check(Curl("POST", "/skill/stop").code == 411 || Curl("POST", "/skill/stop").code == 504, "POST without a body is handled");

// ================================================================ rails: pure rule checks
Decision Sk(string? s) => Rails.CheckSkill(s);
Check(Sk("Thieving").Code == 403 && Sk("Thieving").Rule == "thieving_off", "skill: Thieving refused (403 thieving_off)");
Check(Sk("Farming").Code == 403 && Sk("Farming").Rule == "farming_automations", "skill: Farming refused (403, automations own it)");
foreach (var c in new[] { "Attack", "Strength", "Defence", "Ranged", "Magic", "Hitpoints", "Prayer", "Slayer", "MelvorBase:Combat" })
    Check(Sk(c).Code == 403 && Sk(c).Rule == "combat", $"skill: {c} refused as combat");
Check(Sk("Ranching").Code == 403 && Sk("Ranching").Rule == "not_allowlisted", "skill: passive Ranching not startable");
Check(Sk("").Code == 400 && Sk(null).Code == 400, "skill: missing skill is 400");
foreach (var s in Rails.StartableSkills) Check(Sk(s).Ok && Sk("MelvorBase:" + s.ToLowerInvariant()).Ok, $"skill: {s} allowed (short, full, any case)");
Check(Rails.CheckStopAfter(null).Ok && Rails.CheckStopAfter(60).Ok && Rails.CheckStopAfter(0).Code == 400 && Rails.CheckStopAfter(90_000).Code == 400, "stop_after: 1..86400 s");

Rails.ShopFacts Shop(string id = "MelvorBase:CopperAxeHead", string cat = "MelvorBase:WoodcuttingUpgrades", long gold = 1000, long have = 100,
    bool upgrade = true, bool bought = false, bool reqs = true, long wallet = 110_509, IReadOnlyList<string>? gear = null,
    IReadOnlyList<(string, long)>? other = null, int capped = 1, string sub = "MelvorBase:WoodcuttingTools")
    => new(id, cat, sub, upgrade, bought, reqs, gold, other ?? Array.Empty<(string, long)>(),
        new[] { new Rails.ItemCost("MelvorBase:CopperBar", 15, have) }, gear ?? Array.Empty<string>(), wallet, capped);
Decision Buy(Rails.ShopFacts f, int qty = 1, long? max = 5_000) => Rails.CheckShop(f, qty, max, C);
var okBuy = Buy(Shop());
Check(okBuy.Ok && !okBuy.NoOp && (long)okBuy.Would["gold_after"]! == 109_509, "shop: affordable skill upgrade allowed; would shows gold after");
Check(Buy(Shop(), max: null).Code == 400 && Buy(Shop(), max: 0).Code == 400, "shop: max_gold is required");
Check(Buy(Shop(), qty: 2).Code == 403 && Buy(Shop(), qty: 2).Rule == "qty_cap", "shop: qty over 1 refused by default");
Check(Buy(Shop(), qty: 0).Code == 400, "shop: qty 0 is 400");
foreach (var (cat, label) in new[] { ("BankSlots", "bank slots"), ("Combat", "combat upgrades"), ("Slayer", "slayer"), ("Quests", "quest gear"), ("ThievingUpgrades", "thieving") })
    Check(Buy(Shop(cat: "MelvorBase:" + cat)).Code == 403 && Buy(Shop(cat: "MelvorBase:" + cat)).Rule == "needs_owner", $"shop: {label} category refused (403 needs_owner)");
foreach (var id in new[] { "BankSpaceWoodcutting1", "FarmhandI", "FarmhandIV", "CopperCookstation", "DragonCookstation", "CopperFirePit", "Wine", "UnlockBonfire", "AutoEat2", "BattleLoadout", "CombatToolbelt", "CopperSlayerPermit" })
    Check(Buy(Shop(id: "MelvorBase:" + id, cat: "MelvorBase:GeneralUpgrades")).Rule == "needs_owner", $"shop: {id} refused by id even in another category");
Check(Buy(Shop(id: "SteelAxeHead")).Rule == "needs_owner", "shop: config shop_deny_ids extends the deny list");
Check(Buy(Shop(gear: new[] { "MelvorBase:BronzeSword" })).Rule == "needs_owner", "shop: anything that provides gear refused");
Check(Buy(Shop(other: new[] { ("MelvorBase:SlayerCoins", 10L) })).Rule == "needs_owner", "shop: slayer-coin (combat currency) costs refused");
Check(Buy(Shop(gold: 3_000_000), max: 5_000_000).Rule == "gold_cap", "shop: over the 2,000,000 gp config cap refused");
Check(Buy(Shop(gold: 1000), max: 500).Rule == "max_gold", "shop: over the call's max_gold refused");
Check(Buy(Shop(wallet: 999)).Code == 422 && Buy(Shop(wallet: 999)).Rule == "not_affordable", "shop: not enough gold refused (422)");
Check(Buy(Shop(have: 14)).Rule == "not_affordable", "shop: missing item costs refused (422)");
Check(Buy(Shop(reqs: false)).Rule == "requirements", "shop: unmet requirements refused (422)");
Check(Buy(Shop(capped: 0, upgrade: false)).Rule == "buy_limit", "shop: game buy limit respected");
Check(Buy(Shop(bought: true)).Ok && Buy(Shop(bought: true)).NoOp, "shop: an upgrade already owned is a no-op");

Rails.SellFacts Item(string id = "MelvorBase:OakLog", long held = 500, bool gear = false, bool locked = false, bool exists = true, long price = 5)
    => new(id, exists, gear, locked, held, price);
Decision Sell(Rails.SellFacts f, long qty = 100, long keep = 0) => Rails.CheckSell(f, qty, keep, C);
Check(Sell(Item()).Ok && (long)Sell(Item()).Would["gold_gain_estimate"]! == 500, "sell: surplus logs allowed, gold estimate shown");
Check(Sell(Item("MelvorBase:MahoganyLog")).Rule == "never_sell" && Sell(Item("MahoganyLog")).Code == 403, "sell: Mahogany logs never sold");
Check(Sell(Item("Feathers")).Rule == "never_sell", "sell: config sell_deny_ids extends the deny list");
Check(Sell(Item("MelvorBase:BronzeSword", gear: true)).Rule == "never_sell_gear", "sell: equipment never sold");
Check(Sell(Item("MelvorBase:AdamantDefender", held: 1, gear: true), qty: 1).Rule == "keep_last", "sell: the last Adamant Defender is kept");
Check(Sell(Item("MelvorBase:AdamantDefender", held: 5, gear: true), qty: 4).Ok, "sell: spare Adamant Defenders above 1 may be sold");
Check(Sell(Item("MelvorBase:AdamantDefender", held: 5, gear: true), qty: 5).Rule == "keep_last", "sell: all 5 Adamant Defenders refused (keeps 1)");
Check(Sell(Item(), qty: 10_001).Rule == "qty_cap", "sell: over the per-call qty cap refused");
Check(Sell(Item(locked: true)).Rule == "locked", "sell: locked bank stack refused");
Check(Sell(Item(held: 50)).Rule == "keep", "sell: more than held refused");
Check(Sell(Item(held: 100), qty: 60, keep: 50).Rule == "keep", "sell: the request's keep is honoured");
Check(Sell(Item(exists: false)).Code == 404, "sell: unknown item is 404");
Check(Sell(Item(), qty: 0).Code == 400, "sell: qty 0 is 400");

// ================================================================ dispatcher: dry run, audit, kill switch, gate, frames
string dAudit = Path.Combine(tmp, "dispatch", "audit.jsonl");
bool killNow = false, gateNow = true;
object? gameNow = new object();
var stopFrames = new CancellationTokenSource();
var frames = new Thread(() =>
{
    while (!stopFrames.IsCancellationRequested) { Interlocked.Increment(ref T.Frame); FramePump.PumpWrites(T.Paused); Thread.Sleep(10); }
}) { IsBackground = true };
frames.Start();
var disp = new WriteDispatcher(new IWriteEndpoint[] { new Fake("/fake/ok", true), new Fake("/fake/refuse", false) }, new Audit(dAudit),
    () => gameNow, job => FramePump.RunWrite(job, 1500, () => T.Paused),
    () => killNow ? new[] { "mod-disabled" } : Array.Empty<string>(), () => (gateNow, gateNow ? "ok" : "hash mismatch"));
(int code, JsonElement body) D(string path, string json)
{
    var (c, b) = disp.Handle(path, Encoding.UTF8.GetBytes(json));
    return (c, JsonDocument.Parse(b).RootElement.Clone());
}
int lines() => AuditLines(dAudit).Count;

var r1 = D("/fake/ok", "{}");
Check(r1.code == 200 && Str(r1.body, "dry_run") == "True" && Str(r1.body, "applied") == "False" && T.Applied == 0, "dry_run defaults to true: checks run, nothing applied");
var a1 = AuditLines(dAudit).Last();
Check(Str(a1, "phase") == "dry_run" && Str(a1, "endpoint") == "/fake/ok" && Str(a1, "would").Contains("thing"), "dry run audited with what would happen");
var r2 = D("/fake/ok", "{\"dry_run\":true,\"x\":1}");
Check(r2.code == 200 && T.Applied == 0, "explicit dry_run true changes nothing");
var r3 = D("/fake/ok", "{\"dry_run\":false,\"x\":1}");
var last2 = AuditLines(dAudit).TakeLast(2).ToList();
Check(r3.code == 200 && Str(r3.body, "applied") == "True" && T.Applied == 1, "dry_run false applies once");
Check(Str(last2[0], "phase") == "intent" && Str(last2[1], "phase") == "result" && Str(last2[0], "id") == Str(last2[1], "id"), "real write audited as intent then result (same id)");
var r4 = D("/fake/refuse", "{\"dry_run\":false}");
Check(r4.code == 403 && T.Applied == 1 && Str(AuditLines(dAudit).Last(), "phase") == "refused" && Str(AuditLines(dAudit).Last(), "rule") == "test_rule", "a refused write is not applied and is audited with its rule");
int before = lines();
Check(D("/fake/ok", "{\"nope\":1}").code == 400 && lines() == before + 1, "unknown body field is 400 (audited)");
Check(D("/fake/ok", "not json").code == 400 && D("/fake/ok", "[1]").code == 400 && D("/fake/ok", "{\"dry_run\":\"no\"}").code == 400, "bad JSON / non-object / non-bool dry_run are 400");
Check(D("/nope", "{}").code == 404, "unknown write route is 404 (audited)");

killNow = true;
var k1 = D("/fake/ok", "{\"dry_run\":false}");
var k2 = D("/fake/ok", "{}");
Check(k1.code == 423 && k2.code == 423 && T.Applied == 1 && Str(AuditLines(dAudit).Last(), "rule") == "kill_switch", "kill switch: every write refused (423), dry runs too, audited");
killNow = false;

gateNow = false;
Check(D("/fake/ok", "{\"dry_run\":false}").code == 409 && T.Applied == 1 && Str(AuditLines(dAudit).Last(), "rule") == "version_gate", "version gate closed: writes refused (409), audited");
gateNow = true;

gameNow = null;
Check(D("/fake/ok", "{\"dry_run\":false}").code == 409 && Str(AuditLines(dAudit).Last(), "rule") == "no_character" && T.Applied == 1, "no character open: refused (409)");
gameNow = new object();

// held during offline catch-up, then run when it ends
T.Paused = true;
var held = Task.Run(() => D("/fake/ok", "{\"dry_run\":false}"));
Thread.Sleep(400);
Check(!held.IsCompleted && T.Applied == 1, "write held (not run) while the game computes offline progress");
T.Paused = false;
held.Wait(3000);
Check(held.Result.code == 200 && T.Applied == 2, "held write runs once offline progress ends");

// cancelled if offline catch-up outlasts the wait; never runs afterwards
T.Paused = true;
var cancelled = D("/fake/ok", "{\"dry_run\":false}");
T.Paused = false;
Thread.Sleep(300);
Check(cancelled.code == 503 && Str(cancelled.body, "rule") == "offline_progress" && T.Applied == 2, "write still held at timeout is cancelled (503) and never applied later");

// kill switch appearing while the write waits in the queue
T.Paused = true;
var queuedThenKilled = Task.Run(() => D("/fake/ok", "{\"dry_run\":false}"));
Thread.Sleep(200);
killNow = true;
T.Paused = false;
queuedThenKilled.Wait(3000);
killNow = false;
Check(queuedThenKilled.Result.code == 423 && T.Applied == 2, "kill switch re-checked on the main thread right before the game call");

// one write per frame
T.Paused = true;
var burst = Enumerable.Range(0, 3).Select(_ => Task.Run(() => D("/fake/ok", "{\"dry_run\":false}"))).ToArray();
Thread.Sleep(300);
T.Paused = false;
Task.WaitAll(burst, 5000);
List<long> lastThree; lock (T.Frames) lastThree = T.Frames.TakeLast(3).ToList();
Check(burst.All(b => b.Result.code == 200) && lastThree.Distinct().Count() == 3, $"three queued writes ran in three different frames ({string.Join(",", lastThree)})");

// no audit, no write
string badAudit = Path.Combine(tmp, "audit-is-a-dir");
Directory.CreateDirectory(badAudit);
var disp2 = new WriteDispatcher(new IWriteEndpoint[] { new Fake("/fake/ok", true) }, new Audit(badAudit), () => new object(),
    job => FramePump.RunWrite(job, 1500, () => false), () => Array.Empty<string>(), () => (true, "ok"));
int beforeApplied = T.Applied;
var na = disp2.Handle("/fake/ok", "{\"dry_run\":false}"u8.ToArray());
Check(na.Item1 == 500 && T.Applied == beforeApplied && Encoding.UTF8.GetString(na.Item2).Contains("audit_unavailable"), "audit log unwritable: the write is refused, nothing applied");
Check(File.GetUnixFileMode(dAudit) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "audit file mode is 0600");
stopFrames.Cancel();

// ================================================================ real endpoints through the socket (no game here)
typeof(BridgeHost).GetMethod("ResetWrites", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
File.WriteAllText(killFile, "");
int pre = AuditLines(auditPath).Count;
var ks = Curl("POST", "/astrology/study", "{\"constellation\":\"Ko\"}");
Check(ks.code == 423 && ks.body.Contains("kill_switch"), "POST /astrology/study with the kill switch file present: 423");
foreach (var (route, json) in new[] { ("/astrology/unlock", "{\"constellation\":\"Ko\"}"), ("/skill/start", "{\"skill\":\"Woodcutting\",\"target\":\"OakTree\"}"), ("/skill/stop", "{}"),
    ("/shop/buy", "{\"purchase_id\":\"CopperAxeHead\",\"max_gold\":1000}"), ("/bank/sell", "{\"item\":\"OakLog\",\"qty\":1}") })
    Check(Curl("POST", route, json).code == 423, $"POST {route}: kill switch refuses it");
var real = AuditLines(auditPath).Skip(pre).ToList();
Check(real.Count >= 6 && real.All(l => Str(l, "rule") == "kill_switch") && Str(real[0], "endpoint") == "/astrology/study" && Str(real[0], "args").Contains("Ko"), "every refused call is in audit.jsonl with its args");
Check(Curl("POST", "/skill/start", "{\"skill\":\"Woodcutting\",\"bogus\":1}").code == 400, "unknown field on a real endpoint is 400");
File.Delete(killFile);

VersionGate.Check(gameDll, new string('0', 64));
Check(Curl("POST", "/skill/stop", "{}").code == 409 && Str(AuditLines(auditPath).Last(), "rule") == "version_gate", "gate mismatch: real writes refused (409), audited");
VersionGate.Check(gameDll, hash);
sw.Restart();
var tm = Curl("POST", "/skill/stop", "{}");
Check(tm.code == 504 && Str(AuditLines(auditPath).Last(), "rule") == "timeout" && sw.ElapsedMilliseconds < 7000, $"no main loop: a write times out in {sw.ElapsedMilliseconds} ms, cancelled and audited");

// fail closed on a different game build (reads)
VersionGate.Check(gameDll, new string('0', 64));
var closed = Curl("GET", "/state");
var hc = Curl("GET", "/health");
Check(closed.code == 409 && Curl("GET", "/events").code == 409, "gate mismatch: /state and /events refused (409)");
Check(hc.code == 200 && hc.body.Contains("\"ok\":false") && hc.body.Contains("hash does not match"), "gate mismatch: /health still answers with the reason");
VersionGate.Check(gameDll, null);
Check(!VersionGate.Ok && VersionGate.Reason.Contains("no expected"), "no expected hash configured: gate closed");
VersionGate.Check(gameDll, hash);

// ================================================================ melvorctl
(int exit, string output) Ctl(params string[] a)
{
    var psi = new ProcessStartInfo("python3") { RedirectStandardOutput = true };
    psi.ArgumentList.Add($"{root}/scripts/melvorctl"); foreach (var x in a) psi.ArgumentList.Add(x);
    psi.Environment["MELVOR_AGENT_CONFIG"] = cfg;
    var p = Process.Start(psi)!; string o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return (p.ExitCode, o.Trim());
}
var hh = Ctl("health");
Check(hh.exit == 0 && hh.output.StartsWith("{\"ok\":true"), "melvorctl health prints compact JSON");
Check(Ctl("events", "--since", "0").output.Contains("\"events\""), "melvorctl events works");
Check(RunoutMath.Compute(null, 3, 1, 1, 1) == null, "runout: gathering with no inputs is null");
Check(RunoutMath.Compute(new[] { new RunoutCost("Bone", 5, 1) }, 3, 1, 1, 0.5) is { CraftsLeft: 5 }, "runout: 1-input crafts_left from bank count");
File.WriteAllText(killFile, "");
var cmds = new (string[] Args, string Endpoint, string ArgsHas)[]
{
    (new[] { "study", "Ko" }, "/astrology/study", "Ko"),
    (new[] { "unlock", "Ko", "--node", "KoMinor1" }, "/astrology/unlock", "KoMinor1"),
    (new[] { "start", "Fishing", "RawSeaBream", "--location", "LemvorPier", "--stop-after", "600" }, "/skill/start", "600"),
    (new[] { "stop" }, "/skill/stop", ""),
    (new[] { "buy", "CopperAxeHead", "--max-gold", "1000" }, "/shop/buy", "1000"),
    (new[] { "sell", "OakLog", "5", "--keep", "100" }, "/bank/sell", "OakLog"),
};
foreach (var (a, ep, has) in cmds)
{
    var o = Ctl(a);
    var l = AuditLines(auditPath).Last();
    Check(o.exit == 1 && Str(l, "endpoint") == ep && Str(l, "dry_run") == "True" && Str(l, "args").Contains(has), $"melvorctl {a[0]} defaults to a dry run ({ep})");
}
Ctl("sell", "OakLog", "5", "--yes");
Check(Str(AuditLines(auditPath).Last(), "dry_run") == "False", "melvorctl --yes sends dry_run false");
Check(Ctl("sell", "OakLog").exit == 2 || Ctl("buy", "CopperAxeHead").exit == 2, "melvorctl refuses incomplete arguments locally (buy needs --max-gold)");
File.Delete(killFile);

Console.WriteLine(failures == 0 ? "\nALL SMOKE CHECKS PASSED" : $"\n{failures} SMOKE CHECK(S) FAILED");
try { Directory.Delete(tmp, true); } catch { }
return failures == 0 ? 0 : 1;

sealed class Fake(string route, bool allow) : IWriteEndpoint
{
    public string Route => route;
    public IReadOnlyCollection<string> Fields => new[] { "x" };
    public Prepared Prepare(object game, JsonElement args)
    {
        if (!allow) return new Prepared { Decision = Decision.Refuse(403, "test_rule", "refused for the test") };
        var d = new Decision().Pass("test check");
        d.Would["thing"] = "would happen";
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                T.Applied++;
                lock (T.Frames) T.Frames.Add(Interlocked.Read(ref T.Frame));
                return new Dictionary<string, object?> { ["ok"] = true };
            },
        };
    }
}

static class T
{
    public static int Applied;
    public static long Frame;
    public static volatile bool Paused;
    public static readonly List<long> Frames = new();
}

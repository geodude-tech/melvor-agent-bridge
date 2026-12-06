using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using MelvorAgentBridge;
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

string root = args[0];
string tmp = Directory.CreateTempSubdirectory("mab-smoke").FullName;
string sock = Path.Combine(tmp, "state", "melvor-agent.sock");
string gameDll = Path.Combine(root, "ref", "GamesByMalcs.Melvor2.dll");
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

(int code, string body) Curl(string method, string path)
{
    var p = Process.Start(new ProcessStartInfo("curl", $"-s -m 6 -X {method} -w \"\\n%{{http_code}}\" --unix-socket {sock} http://localhost{path}") { RedirectStandardOutput = true })!;
    string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
    int nl = o.LastIndexOf('\n');
    return (int.TryParse(o[(nl + 1)..], out int c) ? c : -1, nl < 0 ? "" : o[..nl]);
}

// config with the right hash
string cfg = Path.Combine(tmp, "config.json");
string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(gameDll))).ToLowerInvariant();
File.WriteAllText(cfg, $"{{\"socket_path\":\"{sock}\",\"expected_game_sha256\":\"{hash}\",\"log_path\":\"{tmp}/bridge.log\",\"kill_switch_files\":[\"{tmp}/mod-disabled\"]}}");
Environment.SetEnvironmentVariable("MELVOR_AGENT_CONFIG", cfg);
BridgeConfig.Load();
Check(BridgeConfig.Current.SocketPath == sock && BridgeConfig.Current.ExpectedGameSha256 == hash, "config file is read (socket path, expected hash)");

// a stale socket left behind by a crashed run
Directory.CreateDirectory(Path.GetDirectoryName(sock)!);
// (.NET unlinks on dispose, so make the leftover with python, which does not, as a crashed process would leave it)
Process.Start("python3", new[] { "-c", $"import socket; socket.socket(socket.AF_UNIX).bind('{sock}')" })!.WaitForExit();
bool staleThere = true; try { File.GetAttributes(sock); } catch { staleThere = false; }
Check(staleThere, "stale socket file present before start");

VersionGate.Check(gameDll, BridgeConfig.Current.ExpectedGameSha256);
Check(VersionGate.Ok, "version gate opens when the hash matches");

var handle = (Func<string, string, (int, byte[])>)Delegate.CreateDelegate(typeof(Func<string, string, (int, byte[])>),
    typeof(BridgeHost).GetMethod("Handle", BindingFlags.NonPublic | BindingFlags.Static)!);
var server = new UnixHttpServer(sock, handle);
Check(server.Start(), "server starts and replaces the stale socket");
var mode = File.GetUnixFileMode(sock);
Check(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), $"socket mode is 0600 ({mode})");
Check(File.GetUnixFileMode(Path.GetDirectoryName(sock)!) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "socket directory mode is 0700");
Check(!new UnixHttpServer(sock, handle).Start(), "a second server refuses to steal a live socket");

var h = Curl("GET", "/health");
Check(h.code == 200 && h.body.Contains("\"ok\":true") && h.body.Contains("\"writes\":\"not_built\"") && h.body.Contains("\"engaged\":false"), $"/health 200, gate ok, writes not_built, kill switch off: {h.body[..Math.Min(160, h.body.Length)]}...");
File.WriteAllText(Path.Combine(tmp, "mod-disabled"), "");
Check(Curl("GET", "/health").body.Contains("\"engaged\":true"), "/health reports the kill switch when the file exists");
var ev = Curl("GET", "/events?since=0");
Check(ev.code == 200 && ev.body.Contains("\"events\":[]"), $"/events answers from the ring buffer: {ev.body}");
var sw = Stopwatch.StartNew();
var st = Curl("GET", "/state");
Check(st.code == 504 && sw.ElapsedMilliseconds < 5000, $"/state without a game main loop times out cleanly in {sw.ElapsedMilliseconds} ms ({st.code})");
Check(Curl("GET", "/state?fields=nope").code == 400, "/state rejects unknown fields");
Check(Curl("POST", "/state").code == 405, "POST is refused (read-only)");
Check(Curl("GET", "/action").code == 404, "no action endpoint exists");

// fail closed on a different game build
VersionGate.Check(gameDll, new string('0', 64));
var closed = Curl("GET", "/state");
var hc = Curl("GET", "/health");
Check(closed.code == 409 && Curl("GET", "/events").code == 409, $"gate mismatch: /state and /events refused (409): {closed.body}");
Check(hc.code == 200 && hc.body.Contains("\"ok\":false") && hc.body.Contains("hash does not match"), "gate mismatch: /health still answers with the reason");
VersionGate.Check(gameDll, null);
Check(!VersionGate.Ok && VersionGate.Reason.Contains("no expected"), "no expected hash configured: gate closed");

// melvorctl against the live socket
VersionGate.Check(gameDll, hash);
var ctl = Process.Start(new ProcessStartInfo("python3", $"{root}/scripts/melvorctl health") { RedirectStandardOutput = true, Environment = { ["MELVOR_AGENT_CONFIG"] = cfg } })!;
string co = ctl.StandardOutput.ReadToEnd(); ctl.WaitForExit();
Check(ctl.ExitCode == 0 && co.StartsWith("{\"ok\":true"), $"melvorctl health prints compact JSON: {co.Trim()[..Math.Min(80, co.Trim().Length)]}...");
var ctl2 = Process.Start(new ProcessStartInfo("python3", $"{root}/scripts/melvorctl events --since 0") { RedirectStandardOutput = true, Environment = { ["MELVOR_AGENT_CONFIG"] = cfg } })!;
string co2 = ctl2.StandardOutput.ReadToEnd(); ctl2.WaitForExit();
Check(ctl2.ExitCode == 0 && co2.Contains("\"events\""), "melvorctl events works");

Console.WriteLine(failures == 0 ? "\nALL SMOKE CHECKS PASSED" : $"\n{failures} SMOKE CHECK(S) FAILED");
try { Directory.Delete(tmp, true); } catch { }
return failures == 0 ? 0 : 1;

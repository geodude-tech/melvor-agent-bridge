using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MelvorAgentBridge.Writes;

/// <summary>
/// Append-only JSON lines: every write call, dry or real, accepted or refused. A real write gets an "intent"
/// line before the game call and a "result" line after it, so a crash in between still leaves a trace.
/// File mode 0600; rotated to .1 past 10 MB. Never throws.
/// </summary>
public sealed class Audit
{
    const long MaxBytes = 10L << 20;
    readonly object _gate = new();
    long _seq;
    public string Path { get; }

    public Audit(string path) { Path = path; }

    public long NextId() => Interlocked.Increment(ref _seq);

    public bool Append(long id, string phase, string endpoint, JsonElement? args, bool dryRun, int code, Action<Utf8JsonWriter>? extra = null)
    {
        try
        {
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("ts", DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"));
                w.WriteNumber("id", id);
                w.WriteString("phase", phase);
                w.WriteString("endpoint", endpoint);
                w.WriteBoolean("dry_run", dryRun);
                w.WriteNumber("code", code);
                if (args is { } a) { w.WritePropertyName("args"); a.WriteTo(w); }
                extra?.Invoke(w);
                w.WriteEndObject();
            }
            ms.WriteByte((byte)'\n');
            lock (_gate)
            {
                string dir = System.IO.Path.GetDirectoryName(Path)!;
                Directory.CreateDirectory(dir);
                if (File.Exists(Path) && new FileInfo(Path).Length > MaxBytes) File.Move(Path, Path + ".1", overwrite: true);
                bool fresh = !File.Exists(Path);
                using (var f = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    f.Write(ms.GetBuffer(), 0, (int)ms.Length);
                if (fresh) File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            return true;
        }
        catch (Exception e) { Log.Write("audit write failed: " + e.Message); return false; }
    }
}

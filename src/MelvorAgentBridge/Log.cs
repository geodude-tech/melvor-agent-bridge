using System;
using System.IO;

namespace MelvorAgentBridge;

/// <summary>Plain-text log, rewritten each game start. Never throws.</summary>
public static class Log
{
    static readonly object Gate = new();
    public static string FilePath { get; private set; } = Path.Combine(Path.GetTempPath(), "melvor-agent-bridge.log");

    internal static void StartSession(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            FilePath = path;
        }
        catch { }
    }

    public static void Write(string msg)
    {
        try { lock (Gate) File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}\n"); } catch { }
    }
}

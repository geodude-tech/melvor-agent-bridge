using System;
using System.IO;
using System.Security.Cryptography;

namespace MelvorAgentBridge;

/// <summary>
/// Fail-closed check that the game assembly is the exact build this bridge was set up for: SHA-256 of
/// GamesByMalcs.Melvor2.dll against expected_game_sha256 in the config. On any mismatch or error, only /health
/// answers (with the reason) and every other endpoint is refused.
/// </summary>
public static class VersionGate
{
    public static bool Ok { get; private set; }
    public static string Reason { get; private set; } = "not checked yet";
    public static string? Actual { get; private set; }

    public static void Check(string gameDll, string? expected)
    {
        try
        {
            using FileStream f = File.OpenRead(gameDll);
            Actual = Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
            if (string.IsNullOrEmpty(expected)) { Ok = false; Reason = "no expected_game_sha256 in config"; }
            else if (Actual != expected) { Ok = false; Reason = "game assembly changed (game update?): hash does not match expected_game_sha256"; }
            else { Ok = true; Reason = "ok"; }
        }
        catch (Exception e) { Ok = false; Reason = "hash failed: " + e.Message; }
    }
}

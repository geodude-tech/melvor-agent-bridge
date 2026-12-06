using System.IO;
using System.Text.Json;

namespace MelvorAgentBridge;

internal static class Json
{
    public static byte[] Error(string message, string? reason = null)
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", false);
            w.WriteString("error", message);
            if (reason != null) w.WriteString("reason", reason);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }
}

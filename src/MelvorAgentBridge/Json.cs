using System;
using System.Collections;
using System.Collections.Generic;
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

    /// <summary>Writes plain values: null, string, bool, integers, floating point, JsonElement, dictionaries and lists of these.</summary>
    public static void Value(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case double d: w.WriteNumberValue(Math.Round(d, 4)); break;
            case JsonElement e: e.WriteTo(w); break;
            case IDictionary<string, object?> m:
                w.WriteStartObject();
                foreach (var kv in m) { w.WritePropertyName(kv.Key); Value(w, kv.Value); }
                w.WriteEndObject();
                break;
            case IEnumerable list:
                w.WriteStartArray();
                foreach (object? x in list) Value(w, x);
                w.WriteEndArray();
                break;
            default: w.WriteStringValue(v.ToString()); break;
        }
    }

    public static byte[] Bytes(object? v)
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) Value(w, v);
        return ms.ToArray();
    }
}

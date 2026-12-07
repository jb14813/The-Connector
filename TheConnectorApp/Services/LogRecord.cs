using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TheConnectorApp.Services;

/// <summary>
/// Severity level for a log record. Maps to both tagged-text prefix and NDJSON "lvl" field.
/// </summary>
internal enum NetLogLevel { Info, Warn, Error }

/// <summary>
/// Subsystem tag for a networking log record. Networking categories route to
/// network_traffic.log and/or network_messages.log; non-networking categories
/// (App, Ui, etc.) flow to app.log via the AssistantLogger shim.
/// </summary>
internal enum NetLogCategory
{
    Ssh,
    Tunnel,
    Vnc,
    Ccs,
    Ftp,
    Ipc,
    Ping,
    // Non-networking — used by the AssistantLogger shim to app.log:
    App,
}

/// <summary>
/// Immutable structured log record. Held briefly on the producer thread,
/// enqueued into a NetLogWriter's queue, and serialized on the writer thread.
///
/// Two serializations are supported:
///   ToNdjson()       — single-line JSON object for network_traffic.log
///   ToTaggedText()   — human-readable "ts [LVL] [cat] [tab] message" for the others
/// </summary>
internal sealed class LogRecord
{
    public DateTime Timestamp { get; init; }
    public NetLogLevel Level { get; init; }
    public NetLogCategory Category { get; init; }
    public string? Tab { get; init; }
    public string? Event { get; init; }
    public string Message { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, object?>? Fields { get; init; }
    public Exception? Exception { get; init; }

    public string ToNdjson()
    {
        // NDJSON: one JSON object per line. Fields are promoted to top-level
        // keys for easy jq / grep queries. "ts" uses ISO-8601 UTC for sortability
        // across timezones.
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { SkipValidation = true }))
        {
            writer.WriteStartObject();
            writer.WriteString(
                "ts",
                Timestamp.ToUniversalTime().ToString(
                    "yyyy-MM-ddTHH:mm:ss.fff'Z'",
                    CultureInfo.InvariantCulture));
            writer.WriteString("lvl", LevelToString(Level));
            writer.WriteString("cat", CategoryToString(Category));
            if (Tab is not null) writer.WriteString("tab", Tab);
            if (Event is not null) writer.WriteString("evt", Event);
            if (!string.IsNullOrEmpty(Message)) writer.WriteString("msg", Message);

            if (Fields is not null)
            {
                foreach (var kv in Fields)
                {
                    // Skip reserved keys to avoid collision with the fixed schema.
                    if (IsReservedKey(kv.Key)) continue;
                    WriteFieldValue(writer, kv.Key, kv.Value);
                }
            }

            if (Exception is not null)
            {
                writer.WriteString("exType", Exception.GetType().Name);
                writer.WriteString("exMsg", Exception.Message);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public string ToTaggedText()
    {
        // Format: "2026-04-23 12:34:56.789 [INFO]  [ssh]    [a3f9] message :: ExType: ExMsg"
        // Level padded to 5 chars, category padded to 8, tab padded to 6 — grep-aligned columns.
        var sb = new StringBuilder(160);
        sb.Append(Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        sb.Append(' ');
        sb.Append('[').Append(LevelToString(Level).PadRight(5)).Append("] ");
        sb.Append('[').Append(CategoryToString(Category).PadRight(8)).Append("] ");
        sb.Append('[').Append((Tab ?? "----").PadRight(4)).Append("] ");

        if (Event is not null)
        {
            sb.Append(Event);
            if (!string.IsNullOrEmpty(Message)) { sb.Append(' '); sb.Append(Message); }
        }
        else if (!string.IsNullOrEmpty(Message))
        {
            sb.Append(Message);
        }

        if (Fields is not null)
        {
            foreach (var kv in Fields)
            {
                if (IsReservedKey(kv.Key)) continue;
                sb.Append(' ').Append(kv.Key).Append('=').Append(FormatFieldValue(kv.Value));
            }
        }

        if (Exception is not null)
        {
            sb.Append(" :: ").Append(Exception.GetType().Name).Append(": ").Append(Exception.Message);
        }

        return sb.ToString();
    }

    private static string LevelToString(NetLogLevel l) => l switch
    {
        NetLogLevel.Info => "INFO",
        NetLogLevel.Warn => "WARN",
        NetLogLevel.Error => "ERROR",
        _ => "INFO",
    };

    private static string CategoryToString(NetLogCategory c) => c switch
    {
        NetLogCategory.Ssh => "ssh",
        NetLogCategory.Tunnel => "tunnel",
        NetLogCategory.Vnc => "vnc",
        NetLogCategory.Ccs => "ccs",
        NetLogCategory.Ftp => "ftp",
        NetLogCategory.Ipc => "ipc",
        NetLogCategory.Ping => "ping",
        NetLogCategory.App => "app",
        _ => "app",
    };

    private static bool IsReservedKey(string key) =>
        key is "ts" or "lvl" or "cat" or "tab" or "evt" or "msg" or "exType" or "exMsg";

    private static void WriteFieldValue(Utf8JsonWriter writer, string key, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNull(key); break;
            case string s: writer.WriteString(key, s); break;
            case bool b: writer.WriteBoolean(key, b); break;
            case int i: writer.WriteNumber(key, i); break;
            case long l: writer.WriteNumber(key, l); break;
            case double d: writer.WriteNumber(key, d); break;
            case float f: writer.WriteNumber(key, f); break;
            default: writer.WriteString(key, value.ToString() ?? string.Empty); break;
        }
    }

    private static string FormatFieldValue(object? value) => value switch
    {
        null => "null",
        string s => s,
        _ => value.ToString() ?? "null",
    };
}

namespace TheConnectorApp.Services;

/// <summary>
/// Producer-facing API for the v6.4.0 unified logging subsystem.
/// Owns four NetLogWriter instances and routes records by API shape:
///
///   NetLog.Traffic(cat, tab, evt, fields)       → network_traffic.log (NDJSON, byte/frame detail)
///   NetLog.TrafficError(cat, tab, evt, ex, ...) → network_traffic.log (Error) + errors.log (tee)
///   NetLog.Info / Warn / Error(cat, ...)        → network_messages.log (tagged text)
///   NetLog.App(level, msg, ex)                  → app.log (AssistantLogger shim entry)
///
/// All Error-level records across every stream are also teed to errors.log
/// so operators have one file to grep for problems.
///
/// Writers are created lazily on first use with defaults from SettingsData.
/// Call ApplyConfig() early in app startup (after SettingsStore.Load) to
/// override the caps with user-configured values. Call Shutdown() on app
/// exit to drain pending records.
/// </summary>
internal static class NetLog
{
    // Defaults match SettingsData field defaults. These are used until
    // ApplyConfig overrides them with settings.json values.
    private const int DefaultMaxSizeMB = 10;
    private const int DefaultMaxBackups = 20;
    private const int DefaultErrorBackups = 50;

    private static readonly NetLogWriterRegistry Writers = new(
        AppPaths.NetworkTrafficLogPath,
        AppPaths.NetworkMessagesLogPath,
        AppPaths.AppLogPath,
        AppPaths.ErrorsLogPath,
        DefaultMaxSizeMB * 1024 * 1024,
        DefaultMaxBackups,
        DefaultErrorBackups);
    private static NetLogLevel _minLevel = NetLogLevel.Info;
    // Gated by the test project's module initializer. When true, every public
    // entry point is a strict no-op — no writer is ever created, so tests that
    // exercise code paths hitting NetLog cannot pollute the user's real log
    // files at %LOCALAPPDATA%\TheConnector\logs. Does not affect direct
    // NetLogWriter instantiation, so NetLogWriterTests continues to exercise
    // the writer against a test-owned temp path.
    private static int _disabled;

    /// <summary>
    /// Silences every static entry point on NetLog. Intended ONLY for the
    /// test project's ModuleInitializer — never call from production code.
    /// </summary>
    public static void DisableForTesting() => Volatile.Write(ref _disabled, 1);

    /// <summary>
    /// Apply runtime caps from settings.json. Safe to call before or after
    /// first use — writers pick up new caps on the next rotation check.
    /// </summary>
    public static void ApplyConfig(int maxSizeMB, int maxBackups, int errorBackups, string? level)
    {
        var maxSizeBytes = MaxSizeBytesFromMegabytes(maxSizeMB);
        var maxBackupCount = Math.Max(1, maxBackups);
        var errorBackupCount = Math.Max(1, errorBackups);
        _minLevel = ParseLevel(level);
        Writers.ApplyConfig(maxSizeBytes, maxBackupCount, errorBackupCount);
    }

    internal static long MaxSizeBytesFromMegabytes(int maxSizeMB) =>
        Math.Max(1L, maxSizeMB) * 1024L * 1024L;

    // ── Traffic stream (NDJSON, machine-readable) ──────────────────────

    /// <summary>Log a byte/frame/channel event to network_traffic.log. Info level.</summary>
    public static void Traffic(
        NetLogCategory cat,
        string? tab,
        string evt,
        IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (Volatile.Read(ref _disabled) != 0) return;
        if (NetLogLevel.Info < _minLevel) return;
        Writers.Get(NetLogStreamKind.Traffic)?.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Info,
            Category = cat,
            Tab = tab,
            Event = evt,
            Fields = fields,
        });
    }

    /// <summary>Log an error-level traffic event (e.g. channel open failure).
    /// Duplicates into errors.log.</summary>
    public static void TrafficError(
        NetLogCategory cat,
        string? tab,
        string evt,
        Exception? ex = null,
        IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (Volatile.Read(ref _disabled) != 0) return;
        Writers.Get(NetLogStreamKind.Traffic)?.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = NetLogLevel.Error,
            Category = cat,
            Tab = tab,
            Event = evt,
            Exception = ex,
            Fields = fields,
        });
    }

    // ── Messages stream (tagged text, human-readable) ──────────────────

    public static void Info(
        NetLogCategory cat,
        string? tab,
        string evt,
        string message = "",
        IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (Volatile.Read(ref _disabled) != 0) return;
        if (NetLogLevel.Info < _minLevel) return;
        Writers.Get(NetLogStreamKind.Messages)?.Enqueue(
            MakeRecord(NetLogLevel.Info, cat, tab, evt, message, null, fields));
    }

    public static void Warn(
        NetLogCategory cat,
        string? tab,
        string evt,
        string message = "",
        IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (Volatile.Read(ref _disabled) != 0) return;
        if (NetLogLevel.Warn < _minLevel) return;
        Writers.Get(NetLogStreamKind.Messages)?.Enqueue(
            MakeRecord(NetLogLevel.Warn, cat, tab, evt, message, null, fields));
    }

    public static void Error(
        NetLogCategory cat,
        string? tab,
        string evt,
        string message = "",
        Exception? ex = null,
        IReadOnlyDictionary<string, object?>? fields = null)
    {
        if (Volatile.Read(ref _disabled) != 0) return;
        Writers.Get(NetLogStreamKind.Messages)?.Enqueue(
            MakeRecord(NetLogLevel.Error, cat, tab, evt, message, ex, fields));
    }

    // ── App stream (AssistantLogger shim entry point) ─────────────────

    /// <summary>
    /// Called by the AssistantLogger shim. Writes to app.log with the
    /// existing message+exception shape — no category discrimination for
    /// non-networking callers during migration.
    /// </summary>
    internal static void App(NetLogLevel level, string message, Exception? ex = null)
    {
        if (Volatile.Read(ref _disabled) != 0) return;
        if (level < _minLevel && level != NetLogLevel.Error) return;
        Writers.Get(NetLogStreamKind.App)?.Enqueue(new LogRecord
        {
            Timestamp = DateTime.Now,
            Level = level,
            Category = NetLogCategory.App,
            Message = message,
            Exception = ex,
        });
    }

    // ── Lifecycle ──────────────────────────────────────────────────────

    /// <summary>Drain and dispose all writers. Called on app shutdown.</summary>
    public static void Shutdown() => Writers.Shutdown();

    // ── Helpers ────────────────────────────────────────────────────────

    private static LogRecord MakeRecord(
        NetLogLevel level,
        NetLogCategory cat,
        string? tab,
        string evt,
        string message,
        Exception? ex,
        IReadOnlyDictionary<string, object?>? fields) =>
        new()
        {
            Timestamp = DateTime.Now,
            Level = level,
            Category = cat,
            Tab = tab,
            Event = evt,
            Message = message,
            Exception = ex,
            Fields = fields,
        };

    internal static NetLogLevel ParseLevel(string? s) => (s?.Trim().ToLowerInvariant()) switch
    {
        "warn" or "warning" => NetLogLevel.Warn,
        "error" => NetLogLevel.Error,
        _ => NetLogLevel.Info,
    };
}

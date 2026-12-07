namespace TheConnectorApp;

internal static class AppPaths
{
    private static readonly object _overrideLock = new();
    private static string? _csvPathOverride;
    // Captured at install time by Installer.ps1 — points at the installer's
    // own path on the network share. UpdateChecker uses its parent directory
    // as the update source; the CSV fallback walks the same parent for a
    // sibling Reports/aircraft_ip_report.csv.
    private static string? _installerPathOverride;
    // Cache of the last TryGetCsvNearInstaller() outcome, keyed by the
    // installer path it was probed against. All access guarded by
    // _overrideLock (single lock prevents any ordering deadlock with
    // override reads/writes).
    //
    // Invariants:
    //   _csvCachePopulated  = true once a probe has published a result
    //   _csvCacheKey        = the installer path that result was probed for
    //   _csvCacheValue      = probed result (null for "no hit" or timeout)
    //   _csvCacheExpiresUtc = when a no-hit entry expires (DateTime.MaxValue
    //                         for hits — hits live until SetPathOverrides
    //                         changes the key)
    //
    // Hits cache indefinitely. No-hit results (both completed-null and
    // timeouts) cache only for CsvCacheNegativeTtl so an offline-then-online
    // share can recover without a restart. File.Exists=false is NOT proof
    // of absence — it can also be a transient network error or access
    // denied — so we treat it the same as a timeout for caching purposes.
    private static string? _csvCacheKey;
    private static string? _csvCacheValue;
    private static bool _csvCachePopulated;
    private static DateTime _csvCacheExpiresUtc;
    private static readonly TimeSpan CsvCacheNegativeTtl = TimeSpan.FromSeconds(30);

    public static string LocalDataRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TheConnector");

    public static string LegacyDataRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TheConnector");

    public static string BaseDirectory { get; } =
        Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory) ?? AppContext.BaseDirectory;

    public static string ReportsDirectory => Path.Combine(BaseDirectory, "Reports");

    public static string DefaultCsvPath => Path.Combine(ReportsDirectory, "aircraft_ip_report.csv");

    // v7.9.2: the Copy companion's inventory lives beside whatever aircraft
    // report the app resolved (override → near-installer → default). Deriving
    // it here means the installer's CsvPath repair and the Settings picker move
    // both files together with no second setting. A CsvPath with no parent
    // directory yields null: Copy shows "report unavailable" rather than
    // silently reading some other folder's inventory (spec §6.1).
    public static string? CopyCsvPath
    {
        get
        {
            var directory = Path.GetDirectoryName(CsvPath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            return Path.Combine(directory, "copy_station_info.csv");
        }
    }

    public static string CsvPath
    {
        get
        {
            lock (_overrideLock)
            {
                // Prefer explicit override when provided.
                if (!string.IsNullOrWhiteSpace(_csvPathOverride))
                {
                    return _csvPathOverride;
                }
            }

            // Fall back to locating the CSV next to the installer path (common network share layout).
            var fromInstaller = TryGetCsvNearInstaller();
            if (!string.IsNullOrWhiteSpace(fromInstaller))
            {
                return fromInstaller;
            }

            return DefaultCsvPath;
        }
    }

    public static void SetPathOverrides(string? csvPath, string? installerPath)
    {
        lock (_overrideLock)
        {
            _csvPathOverride = string.IsNullOrWhiteSpace(csvPath) ? null : csvPath;
            _installerPathOverride = string.IsNullOrWhiteSpace(installerPath) ? null : installerPath;
            // Invalidate the CSV-near-installer cache — any prior result was
            // keyed to a potentially different installer path. The reader's
            // key check would also catch a mismatch, but resetting here keeps
            // state tidy and avoids carrying a stale TTL into the next probe.
            _csvCacheKey = null;
            _csvCacheValue = null;
            _csvCachePopulated = false;
            _csvCacheExpiresUtc = DateTime.MinValue;
        }
    }

    public static string? InstallerPath
    {
        get
        {
            lock (_overrideLock) { return _installerPathOverride; }
        }
    }
    public static string CredentialStorePath => Path.Combine(LocalDataRoot, "credentials.json");
    public static string SettingsPath => Path.Combine(LocalDataRoot, "settings.json");
    public static string PathsConfigPath => Path.Combine(LocalDataRoot, "paths.json");
    public static string LegacyCredentialStorePath => Path.Combine(LegacyDataRoot, "credentials.json");
    public static string LegacySettingsPath => Path.Combine(LegacyDataRoot, "settings.json");
    public static string LegacyPathsConfigPath => Path.Combine(LegacyDataRoot, "paths.json");
    public static string LogDirectory => Path.Combine(LocalDataRoot, "logs");
    public static string RdpTermsrvTargetsPath => Path.Combine(LocalDataRoot, "rdp_termsrv_targets.json");

    // v6.4.0 unified logging — four concern-separated streams.
    // network_traffic.log = NDJSON byte/frame/channel events (high volume, machine-readable).
    // network_messages.log = connection-level human-readable status (low-medium volume).
    // app.log = UI, settings, updater, lifecycle, startup (AssistantLogger shim routes here).
    // errors.log = tee of every Error-level record from the other three streams (triage view).
    public static string NetworkTrafficLogPath => Path.Combine(LogDirectory, "network_traffic.log");
    public static string NetworkMessagesLogPath => Path.Combine(LogDirectory, "network_messages.log");
    public static string AppLogPath => Path.Combine(LogDirectory, "app.log");
    public static string ErrorsLogPath => Path.Combine(LogDirectory, "errors.log");

    public static string? TryGetCsvNearInstaller()
    {
        string? installerPath;
        lock (_overrideLock)
        {
            // Cache hit if: populated AND key matches current installer path
            // (case-insensitive because Windows paths are case-insensitive)
            // AND result is a hit OR the negative-cache TTL hasn't expired.
            if (_csvCachePopulated
                && string.Equals(_csvCacheKey, _installerPathOverride, StringComparison.OrdinalIgnoreCase))
            {
                if (_csvCacheValue is not null || DateTime.UtcNow < _csvCacheExpiresUtc)
                    return _csvCacheValue;
            }
            installerPath = _installerPathOverride;
        }

        if (string.IsNullOrWhiteSpace(installerPath))
        {
            // No anchor → cache null with TTL so repeat calls short-circuit.
            // Publish only if the override is still null — a concurrent
            // SetPathOverrides setting a real path must not be clobbered.
            lock (_overrideLock)
            {
                if (string.Equals(_installerPathOverride, installerPath, StringComparison.OrdinalIgnoreCase))
                {
                    _csvCacheKey = installerPath;
                    _csvCacheValue = null;
                    _csvCachePopulated = true;
                    _csvCacheExpiresUtc = DateTime.UtcNow + CsvCacheNegativeTtl;
                }
            }
            return null;
        }

        // Probe OUTSIDE the lock — File.Exists on an unreachable UNC can
        // take 15-30s. 2s is the cutoff past which "probably offline" is a
        // safer bet than waiting. The underlying task keeps running on a
        // ThreadPool thread if we time out; that orphaned thread is
        // acceptable since this probe happens at most once per TTL window
        // and the thread eventually completes when Windows returns.
        var probe = Task.Run(() =>
        {
            try
            {
                var baseDir = Path.GetDirectoryName(installerPath);
                if (string.IsNullOrWhiteSpace(baseDir)) return null;

                var candidateWithFolder = Path.Combine(baseDir, "Reports", "aircraft_ip_report.csv");
                if (File.Exists(candidateWithFolder)) return candidateWithFolder;

                var candidateSibling = Path.Combine(baseDir, "aircraft_ip_report.csv");
                if (File.Exists(candidateSibling)) return candidateSibling;

                return (string?)null;
            }
            catch
            {
                // Any I/O exception is treated as "no hit" — the negative-TTL
                // cache lets the next call retry after the TTL window.
                return (string?)null;
            }
        });

        bool completed = probe.Wait(TimeSpan.FromSeconds(2));
        string? result = completed ? probe.Result : null;

        // Publish if (and only if) the installer path we probed is still
        // the current override. Case-insensitive comparison so a casing-only
        // change during an in-flight probe doesn't drop a valid result.
        //
        // Note: File.Exists=false is NOT proof of "confirmed absent" — it
        // can also be a transient network error or access denied. We treat
        // completed-null and timeout identically: cache with the negative
        // TTL so repeat probes are bounded, but expire quickly so an
        // offline-then-online share recovers without a restart.
        lock (_overrideLock)
        {
            if (string.Equals(_installerPathOverride, installerPath, StringComparison.OrdinalIgnoreCase))
            {
                _csvCacheKey = installerPath;
                _csvCacheValue = result;
                _csvCachePopulated = true;
                _csvCacheExpiresUtc = result is null
                    ? DateTime.UtcNow + CsvCacheNegativeTtl
                    : DateTime.MaxValue;
            }
        }
        return result;
    }
}

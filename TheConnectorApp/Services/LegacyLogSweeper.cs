namespace TheConnectorApp.Services;

/// <summary>
/// First-run-after-6.4.0 sweep of legacy log files superseded by the unified
/// logging scheme. Removes:
///   - ssh-*.log              (per-session SSH connect logs — folded into network_traffic)
///   - ccs-ftp-*.log          (per-session FTP-ALG logs — folded into network_traffic)
///   - assistant.log          (superseded by app.log)
///   - assistant.log.old      (old rotation scheme, single backup)
///
/// Gated by a marker file so the sweep runs exactly once per install. The
/// marker lives alongside the new log files; deleting it forces a re-sweep
/// (useful in testing).
/// </summary>
internal static class LegacyLogSweeper
{
    private const string MarkerFileName = ".v64_migrated";

    /// <summary>Runs the sweep if the marker file is absent. Idempotent.</summary>
    public static void RunOnce() => RunOnce(AppPaths.LogDirectory);

    /// <summary>Testable overload accepting an explicit directory.</summary>
    public static void RunOnce(string logDirectory)
    {
        try
        {
            if (!Directory.Exists(logDirectory))
            {
                // No log dir → nothing to sweep. Create it and plant the marker
                // so a future assistant.log left by an in-flight install doesn't
                // get swept after 6.4.0 has already been writing to app.log.
                Directory.CreateDirectory(logDirectory);
                WriteMarker(logDirectory);
                return;
            }

            var markerPath = Path.Combine(logDirectory, MarkerFileName);
            if (File.Exists(markerPath)) return;

            // Delete the two per-session prefixes.
            foreach (var prefix in new[] { "ssh-", "ccs-ftp-" })
            {
                foreach (var file in Directory.EnumerateFiles(logDirectory, prefix + "*.log"))
                {
                    try { File.Delete(file); }
                    catch { /* locked or missing — skip */ }
                }
            }

            // Delete the two named assistant files.
            foreach (var name in new[] { "assistant.log", "assistant.log.old" })
            {
                var path = Path.Combine(logDirectory, name);
                if (!File.Exists(path)) continue;
                try { File.Delete(path); }
                catch { /* best effort */ }
            }

            WriteMarker(logDirectory);
        }
        catch
        {
            // Sweep is best-effort. A failure here must not break startup.
        }
    }

    private static void WriteMarker(string logDirectory)
    {
        try
        {
            var markerPath = Path.Combine(logDirectory, MarkerFileName);
            File.WriteAllText(markerPath,
                $"v6.4.0 logging migration completed {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}{Environment.NewLine}");
        }
        catch
        {
            // If we can't write the marker, the sweep will re-run next start —
            // idempotent delete-of-missing is fine.
        }
    }
}

using TheConnectorApp;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// Runs one-time startup housekeeping: legacy log sweep (v6.4.0 migration),
/// remote update check, and RDP temp cleanup on shutdown.
/// </summary>
internal sealed class StartupModule : IDisposable
{
    private readonly UpdateChecker _updateChecker;
    private readonly DailyUpdateScheduler _scheduler;
    private readonly Action _runLegacyLogSweep;
    private readonly Action _cleanupTrackedRdpCredentials;
    private bool _disposed;

    /// <summary>
    /// The Funcs read Form1 state LIVE (installer path + toggles load after
    /// this ctor runs, and can change at runtime via Settings).
    /// </summary>
    public StartupModule(
        Func<string?> getInstallerPath,
        Func<bool> startupCheckEnabled,
        Func<bool> dailyCheckEnabled,
        CancellationToken lifetimeToken,
        bool subscribeSystemEvents = true, // tests pass false — never touch real OS events
        Action? runLegacyLogSweep = null,
        Action? cleanupTrackedRdpCredentials = null)
    {
        _runLegacyLogSweep = runLegacyLogSweep ?? LegacyLogSweeper.RunOnce;
        _cleanupTrackedRdpCredentials = cleanupTrackedRdpCredentials
            ?? CredentialStore.CleanupTrackedRdpCredentials;
        _updateChecker = new UpdateChecker();
        // Sole owner of the scheduler (spec §5): constructs here, disposes below.
        _scheduler = new DailyUpdateScheduler(new DailyUpdateSchedulerOptions
        {
            GetInstallerPath = getInstallerPath,
            StartupCheckEnabled = startupCheckEnabled,
            DailyCheckEnabled = dailyCheckEnabled,
            RunCheck = (path, ct) => _updateChecker.CheckForUpdateNowAsync(path, ct),
            LifetimeToken = lifetimeToken,
            SubscribeSystemEvents = subscribeSystemEvents,
        });
    }

    /// <summary>
    /// Runs all startup tasks. Called once from Form1 constructor.
    /// Best-effort — failures are logged, not thrown.
    /// </summary>
    public void RunStartupTasks()
    {
        // v6.4.0 migration sweep — remove legacy assistant.log / ssh-*.log /
        // ccs-ftp-*.log files from pre-6.4.0 installs. Gated by a marker so it
        // runs exactly once per install. Must run before any log write so the
        // first writes after migration land in the fresh unified streams, not
        // into a mix of old and new files.
        try { _runLegacyLogSweep(); }
        catch (Exception ex) { AssistantLogger.Error("Legacy log sweep failed", ex); }

        // Prior versions ran LogCleaner.PurgeOldLogs here to age out the
        // per-session ssh-*.log / ccs-ftp-*.log files. v6.4.0 no longer writes
        // those files, and LegacyLogSweeper purges any left-overs on first run —
        // so there's nothing left for LogCleaner to do. Retention of the new
        // unified streams is handled by LogRotator inside NetLogWriter.

        try { _cleanupTrackedRdpCredentials(); }
        catch (Exception ex) { AssistantLogger.Error("RDP Credential Manager cleanup failed", ex); }

        // Every-launch startup check (spec Q1), single-flighted + date-stamped
        // by the scheduler. Fire-and-forget like the old EnsureRemoteUpdateCheck.
        _ = _scheduler.RunStartupCheck();
    }

    /// <summary>
    /// Settings-save retry (installer path may have just been corrected).
    /// Routes through RunRetryCheck (review P1): bypasses the startup toggle
    /// and the date gate — a path correction re-checks immediately, spec §4.5
    /// "unchanged behavior" — while keeping single-flight + the burning-
    /// outcome burn, so it still no-ops once a burning outcome happened this
    /// process (NotConfigured/InstallerMissing don't burn → path fix re-checks).
    /// </summary>
    public void RetryUpdateCheck()
    {
        _ = _scheduler.RunRetryCheck();
    }

    /// <summary>
    /// Awaitable manual update check — returns the outcome for UI dispatch.
    /// Does NOT participate in the startup one-shot reservation.
    /// </summary>
    public Task<UpdateCheckResult> CheckForUpdateNowAsync(
        string? installerPathOverride, CancellationToken ct)
        => _updateChecker.CheckForUpdateNowAsync(installerPathOverride, ct);

    /// <summary>
    /// Runs shutdown cleanup tasks. Called from Form1_FormClosing.
    /// Cleans up temp files from previous sessions (RDP, VNC).
    /// </summary>
    public void Cleanup(
        string? localDataRootOverride = null,
        string? vncTempDirectoryOverride = null)
    {
        try
        {
            var rdpDir = Path.Combine(localDataRootOverride ?? AppPaths.LocalDataRoot, "rdp");
            if (Directory.Exists(rdpDir))
            {
                foreach (var file in Directory.EnumerateFiles(rdpDir, "*.rdp"))
                {
                    try { File.Delete(file); }
                    catch { /* best-effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("RDP cleanup failed", ex);
        }

        try { _cleanupTrackedRdpCredentials(); }
        catch (Exception ex) { AssistantLogger.Error("RDP Credential Manager cleanup failed", ex); }

        // Clean up VNC temp files that survived a crash
        try
        {
            var vncDir = vncTempDirectoryOverride
                ?? Path.Combine(Path.GetTempPath(), "TheConnector");
            if (Directory.Exists(vncDir))
            {
                foreach (var file in Directory.EnumerateFiles(vncDir, "vnc-*.vnc"))
                {
                    try { File.Delete(file); }
                    catch { /* best-effort — file may be locked by active VNC viewer */ }
                }
            }
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("VNC cleanup failed", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Unsubscribes the static SystemEvents handlers — Form1 calls this only
        // on the real-exit path (post-_isExiting), never on tray-minimize.
        _scheduler.Dispose();
    }
}

using Microsoft.Win32;

namespace TheConnectorApp.Services;

/// <summary>
/// Injectable seams for DailyUpdateScheduler (UpdateCheckerOptions style).
/// Production wiring lives in StartupModule's constructor.
/// </summary>
internal sealed class DailyUpdateSchedulerOptions
{
    // Local calendar date — "morning login" is a local-time concept (spec §4.4).
    public Func<DateOnly> Today { get; init; } = () => DateOnly.FromDateTime(DateTime.Now);

    // Date gate storage — settings-backed in production (spec Q3: no parallel store).
    public Func<DateOnly?> ReadLastCheckDate { get; init; } = SettingsStore.GetLastUpdateCheckDate;
    public Action<DateOnly> WriteLastCheckDate { get; init; } = SettingsStore.SetLastUpdateCheckDate;

    // Settings → Other toggles, read live at trigger time (spec §4.8).
    public Func<bool> StartupCheckEnabled { get; init; } = () => true;
    public Func<bool> DailyCheckEnabled { get; init; } = () => true;

    // Installer path read live (it can change via Settings after construction).
    public Func<string?> GetInstallerPath { get; init; } = () => null;

    // The actual check — production: UpdateChecker.CheckForUpdateNowAsync.
    // REQUIRED; the ctor throws if left null.
    public Func<string?, CancellationToken, Task<UpdateCheckResult>>? RunCheck { get; init; }

    // App-lifetime token — a shutdown cancels an in-flight morning check.
    public CancellationToken LifetimeToken { get; init; } = CancellationToken.None;

    // Tests set false so no real OS event subscription happens.
    public bool SubscribeSystemEvents { get; init; } = true;
}

/// <summary>
/// Part B of the 2026-06-09 spec: fires the app-update check once per calendar
/// day on user-return signals (unlock/logon/resume), plus an ungated-but-burned
/// startup entry that preserves the old every-launch behavior. One instance
/// owns one in-flight claim so startup and a near-simultaneous login signal
/// can never double-launch the installer (review M2).
///
/// The scheduled path consumes UpdateCheckResult ONLY for the date gate and
/// logging — never routes it to ShowUpdateCheckResult or any MessageBox
/// (spec G4: the installer's own Yes/No prompt is the only surface).
/// </summary>
internal sealed class DailyUpdateScheduler : IDisposable
{
    private readonly DailyUpdateSchedulerOptions _options;
    private readonly object _gate = new();   // guards _inFlight + _startupBurned
    private bool _inFlight;                  // claim-then-run single-flight (review M2)
    private bool _startupBurned;             // mirrors the old EnsureRemoteUpdateCheck reservation
    private volatile bool _disposed;
    private readonly SessionSwitchEventHandler _sessionHandler;
    private readonly PowerModeChangedEventHandler _powerHandler;

    public DailyUpdateScheduler(DailyUpdateSchedulerOptions options)
    {
        _options = options;
        if (_options.RunCheck is null)
            throw new ArgumentException("RunCheck is required", nameof(options));

        // Named delegate instances so Dispose unsubscribes the exact handlers —
        // SystemEvents are STATIC events; a missed unsubscribe leaks for the
        // process lifetime (spec §4.3).
        _sessionHandler = OnSessionSwitch;
        _powerHandler = OnPowerModeChanged;
        if (_options.SubscribeSystemEvents)
        {
            SystemEvents.SessionSwitch += _sessionHandler;
            SystemEvents.PowerModeChanged += _powerHandler;
        }
    }

    // SystemEvents handlers run on a dedicated broadcast thread, NOT the UI
    // thread — everything downstream is thread-safe (Task.Run check,
    // Process.Start launch, locked gate state).
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        // The user-return reasons from spec §4.3: morning unlock, logon,
        // console reattach, RDP-in. Lock/disconnect reasons are ignored.
        if (IsUserReturnSessionSwitchReason(e.Reason))
        {
            _ = RunGatedCheck(); // fire-and-forget; exceptions handled inside
        }
    }

    internal static bool IsUserReturnSessionSwitchReason(SessionSwitchReason reason) =>
        reason is SessionSwitchReason.SessionUnlock
            or SessionSwitchReason.SessionLogon
            or SessionSwitchReason.ConsoleConnect
            or SessionSwitchReason.RemoteConnect;

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _ = RunGatedCheck();
        }
    }

    /// <summary>
    /// Startup entry: every launch (NOT date-gated, spec Q1), burned after a
    /// BURNING outcome (UpdateChecker.IsBurningOutcome — the old reservation's
    /// four-member burn set) so repeat calls this process no-op.
    /// </summary>
    public async Task RunStartupCheck()
    {
        if (_disposed || !_options.StartupCheckEnabled()) return;
        // Null/blank path short-circuits BEFORE the claim — exactly like the
        // old EnsureRemoteUpdateCheck (removed 2026-06-09; see git history): an unconfigured
        // machine gets no check, no date stamp, no settings write. Captured
        // ONCE so the checked path and the ran path are provably identical —
        // a mid-flight Settings clear can't sneak a null into RunCheck and
        // stamp the date on a now-unconfigured machine.
        var installerPath = _options.GetInstallerPath();
        if (string.IsNullOrWhiteSpace(installerPath)) return;
        lock (_gate)
        {
            if (_disposed || _inFlight || _startupBurned) return;
            _inFlight = true; // claim BEFORE running — see RunAndRecordAsync
        }
        await RunAndRecordAsync(installerPath, allowStartupBurn: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Settings-retry entry (review P1; spec §4.5 "unchanged behavior"): a
    /// freshly-corrected installer path re-checks immediately — bypassing the
    /// startup TOGGLE and the date gate — while keeping the single-flight
    /// claim and the burning-outcome burn (a retry after a burning outcome
    /// this process is a no-op, mirroring the old reservation; NotConfigured /
    /// InstallerMissing do NOT burn, so a path correction still re-checks).
    /// </summary>
    public async Task RunRetryCheck()
    {
        if (_disposed) return;
        // Same pre-claim null short-circuit + capture-once as RunStartupCheck.
        var installerPath = _options.GetInstallerPath();
        if (string.IsNullOrWhiteSpace(installerPath)) return;
        lock (_gate)
        {
            if (_disposed || _inFlight || _startupBurned) return;
            _inFlight = true;
        }
        await RunAndRecordAsync(installerPath, allowStartupBurn: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Return-signal entry: at most once per local calendar day (spec §4.4).
    /// </summary>
    public async Task RunGatedCheck()
    {
        if (_disposed || !_options.DailyCheckEnabled()) return;
        // No point probing without a configured path (pre-claim, like startup;
        // captured once so checked path == ran path).
        var installerPath = _options.GetInstallerPath();
        if (string.IsNullOrWhiteSpace(installerPath)) return;
        lock (_gate)
        {
            if (_disposed || _inFlight) return;
            // Read the persisted date INSIDE the claim lock so two signals
            // can't both observe "due" (review M2 — claim-then-run).
            var last = SafeReadLastDate();
            if (last is DateOnly d && d >= _options.Today()) return;
            _inFlight = true;
        }
        await RunAndRecordAsync(installerPath, allowStartupBurn: false).ConfigureAwait(false);
    }

    private async Task RunAndRecordAsync(string installerPath, bool allowStartupBurn)
    {
        try
        {
            var result = await _options.RunCheck!(
                installerPath, _options.LifetimeToken).ConfigureAwait(false);

            // Preserve the old failure logging (UpdateChecker.cs:137-142) —
            // these outcomes are otherwise silent on the scheduled path.
            if (result.Outcome is UpdateCheckOutcome.LaunchFailed or UpdateCheckOutcome.UnknownError)
            {
                AssistantLogger.Error($"Update check ended in {result.Outcome}: {result.Detail}");
            }

            // Date gate: record on every definitive outcome (only
            // RemoteUnreachable retries same-day) — spec §4.4 / review M1.
            if (UpdateChecker.IsDefinitiveOutcome(result.Outcome))
            {
                try { _options.WriteLastCheckDate(_options.Today()); }
                catch (Exception ex) { AssistantLogger.Error("Failed to persist update-check date", ex); }

                // Startup burn uses the NARROWER IsBurningOutcome set so a
                // NotConfigured/InstallerMissing outcome still allows the
                // path-correction retry to re-check this process (spec §4.5).
                if (allowStartupBurn && UpdateChecker.IsBurningOutcome(result.Outcome))
                {
                    lock (_gate) { _startupBurned = true; }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // App shutdown canceled an in-flight check — silent by design.
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Scheduled update check failed", ex);
        }
        finally
        {
            lock (_gate) { _inFlight = false; }
        }
    }

    private DateOnly? SafeReadLastDate()
    {
        try { return _options.ReadLastCheckDate(); }
        catch { return null; } // unreadable settings → treat as never-checked
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            // Share the claim lock with all entry points so disposal either
            // follows an already-claimed check or prevents the claim entirely.
            _disposed = true;
        }
        if (_options.SubscribeSystemEvents)
        {
            SystemEvents.SessionSwitch -= _sessionHandler;
            SystemEvents.PowerModeChanged -= _powerHandler;
        }
    }
}

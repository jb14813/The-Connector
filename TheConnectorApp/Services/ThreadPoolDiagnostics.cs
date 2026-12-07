using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace TheConnectorApp.Services;

/// <summary>
/// Opt-in (env var, default OFF) sampler that logs ThreadPool saturation so a slow-tail
/// repro shows pool starvation in the logs. Enable by setting THECONNECTOR_DIAG_THREADPOOL=1
/// before launch. No-op otherwise. Used to confirm the diagnosis before the fix and validate
/// after; not for normal release runs.
/// </summary>
internal static class ThreadPoolDiagnostics
{
    private static System.Threading.Timer? _timer;

    public static void StartIfEnabled()
    {
        if (Environment.GetEnvironmentVariable("THECONNECTOR_DIAG_THREADPOOL") != "1") return;
        if (_timer is not null) return;
        _timer = new System.Threading.Timer(state =>
        {
            try
            {
                ThreadPool.GetMaxThreads(out var maxW, out _);
                ThreadPool.GetAvailableThreads(out var availW, out _);
                using var process = Process.GetCurrentProcess();
                NetLog.Info(NetLogCategory.App, null, "diag.threadpool",
                    fields: new Dictionary<string, object?>
                    {
                        ["busy_worker_threads"] = maxW - availW,
                        ["max_worker_threads"] = maxW,
                        ["process_threads"] = process.Threads.Count,
                    });
            }
            catch { /* diagnostics must never crash the app */ }
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public static void Stop() => Interlocked.Exchange(ref _timer, null)?.Dispose();
}

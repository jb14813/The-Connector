namespace TheConnectorApp;

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Linq;
using TheConnectorApp.Services;

static class Program
{
    private const string MutexName = "TheConnectorAppSingleton";
    private const string ShowEventName = "TheConnectorAppShowRequest";
    public static EventWaitHandle? ShowEvent { get; private set; }

    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main()
    {
#if !DEBUG
        if (!InstalledLaunchGuard.AllowInstalledLaunch()) return;
#endif
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingToShow();
            return;
        }

        // 2026-06-02: install process-wide exception handlers BEFORE the
        // message loop starts. Previously an exception that escaped a UI event
        // handler, an async-void continuation, a timer callback, or the Form1
        // constructor tore the process down with the default OS crash dialog
        // and wrote nothing to app.log — invisible in the field. Now every such
        // fault is logged (and UI-thread faults are shown to the user and
        // survived rather than fatal). CatchException mode is what routes
        // UI-thread exceptions to Application.ThreadException.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += OnUiThreadException;
        AppDomain.CurrentDomain.UnhandledException += OnFatalException;

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out _);
        ShowEvent = showEvent;
        ApplicationConfiguration.Initialize();
        // Opt-in (THECONNECTOR_DIAG_THREADPOOL=1), default off: log ThreadPool saturation so a
        // slow-tail repro shows pool starvation. No-op in normal runs.
        ThreadPoolDiagnostics.StartIfEnabled();
        try
        {
            using var mainForm = new Form1();
            Application.Run(mainForm);
        }
        finally
        {
            ThreadPoolDiagnostics.Stop();
        }
    }

    private static void OnUiThreadException(object sender, ThreadExceptionEventArgs e)
    {
        // A UI-thread exception that escaped an event handler. Log it and keep
        // the app alive — dropping one click is far better than killing a live
        // SSH/SFTP/FTP session the user has open. CatchException mode routes
        // these here instead of to the default OS crash dialog.
        AssistantLogger.Error("Unhandled UI-thread exception", e.Exception);
        try
        {
            MessageBox.Show(
                $"An unexpected error occurred:\n\n{e.Exception.Message}\n\n" +
                "The error has been logged. If the app becomes unstable, please restart it.",
                "The Connector",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        catch
        {
            // Never let the handler itself throw — that would re-enter the loop.
        }
    }

    private static void OnFatalException(object sender, UnhandledExceptionEventArgs e)
    {
        // A non-UI-thread or otherwise-fatal exception (the runtime is usually
        // tearing the process down — IsTerminating). Best effort is to get a
        // line into app.log before exit so the crash is diagnosable.
        var ex = e.ExceptionObject as Exception;
        AssistantLogger.Error($"Fatal unhandled exception (terminating={e.IsTerminating})", ex);
        try
        {
            MessageBox.Show(
                $"The Connector hit a fatal error and may need to close:\n\n" +
                $"{ex?.Message ?? e.ExceptionObject?.ToString()}\n\nThe error has been logged.",
                "The Connector",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        catch
        {
            // Best effort only — the process may already be unwinding.
        }
    }

    private static void SignalExistingToShow()
    {
        try
        {
            using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
            existingEvent.Set();
            return;
        }
        catch
        {
            // Fall back to window activation if event not found.
        }

        BringExistingToFront();
    }

    private static void BringExistingToFront()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            var others = Process.GetProcessesByName(current.ProcessName);
            try
            {
                foreach (var proc in others)
                {
                    if (proc.Id == current.Id) continue;
                    var handle = proc.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;
                    if (IsIconic(handle))
                    {
                        ShowWindow(handle, SW_RESTORE);
                    }
                    else
                    {
                        ShowWindow(handle, SW_SHOWNORMAL);
                    }
                    SetForegroundWindow(handle);
                    return;
                }
            }
            finally
            {
                foreach (var proc in others) proc.Dispose();
            }
        }
        catch
        {
            // ignore failures to activate existing instance
        }
    }

    private const int SW_RESTORE = 9;
    private const int SW_SHOWNORMAL = 1;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}

using System.Diagnostics;
using System.Globalization;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// VNC server probe/launch + tool launches (SFCS, SSH shell, router, logs folders).
/// Wraps VncService — does not replace it.
/// </summary>
internal sealed class LaunchModule
{
    private readonly VncService _vncService;
    private readonly Infrastructure.ProcessLauncherModule _processLauncher;
    private readonly ISshHostKeyVerifier? _hostKeyVerifier;
    private readonly ISshHostKeyScanner _hostKeyScanner;

    public LaunchModule(
        VncService vncService,
        Infrastructure.ProcessLauncherModule processLauncher,
        ISshHostKeyVerifier? hostKeyVerifier = null,
        ISshHostKeyScanner? hostKeyScanner = null)
    {
        _vncService = vncService ?? throw new ArgumentNullException(nameof(vncService));
        _processLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
        _hostKeyVerifier = hostKeyVerifier;
        _hostKeyScanner = hostKeyScanner ?? new SshHostKeyScanner();
        _vncService.ReadyChanged += () => VncReadyChanged?.Invoke(VncReady);
    }

    internal bool SkipHostKeyPreflightForTest { get; set; }
    internal Func<string?> SshExePathProviderForTest { get; set; } = RemoteCommandService.GetSshExePath;
    // 2026-09-11 (v7.12.4): the app ships TightVNC Viewer in a tightvnc folder
    // next to TheConnector.exe and opens VNC with it directly. A PC without
    // the bundle falls back to the .vnc file's default program, as before.
    internal Func<string?> VncViewerPathProviderForTest { get; set; } =
        () => FindBundledVncViewer(AppPaths.BaseDirectory);

    internal static string? FindBundledVncViewer(string baseDirectory)
    {
        var viewer = Path.Combine(baseDirectory, "tightvnc", "tvnviewer.exe");
        return File.Exists(viewer) ? viewer : null;
    }

    public bool VncReady => _vncService.IsReady;
    /// <summary>True after a successful VNC viewer launch. Reset on Reset() (SSH disconnect).</summary>
    public bool VncLaunched { get; private set; }

    /// <summary>Raised when VNC readiness changes. Arg: isReady.</summary>
    public event Action<bool>? VncReadyChanged;

    /// <summary>Raised when a user-facing message needs to be shown. Args: (message, title, isError).</summary>
    public event Action<string, string, bool>? MessageRequested;

    /// <summary>Raised to ask the user a yes/no question. Args: (title, message) → bool.</summary>
    public Func<string, string, bool>? ConfirmAction { get; set; }

    // ── VNC ──────────────────────────────────────────────────────────

    private string? _lastTempVncPath;

    /// <summary>Start VNC server warmup on the remote host via SSH tunnel.</summary>
    /// <param name="listenOnNetwork">
    /// 2026-09-11 (v8.0.1): true for a copy station, whose VNC button connects
    /// straight to the station; see <see cref="VncService.EnsureVncServerAsync"/>.
    /// </param>
    public async Task WarmUpVncAsync(CancellationToken sessionToken, uint vncPort, bool listenOnNetwork = false)
    {
        await _vncService.EnsureVncServerAsync(vncPort, sessionToken, listenOnNetwork);
    }

    /// <summary>Launch VNC viewer using a generated temp .vnc file with dynamic port and encrypted password.</summary>
    /// <param name="vncUsername">
    /// 2026-09-09 (v7.10.0): optional. Written as a <c>username=</c> line only when
    /// non-blank. TightVNC ignores the key; viewers with MS-Logon support use it.
    /// </param>
    /// <param name="credentialPageName">
    /// Settings page named in the "password required" message: "Credentials" for
    /// aircraft, "Copy-Stations" for a Copy tab.
    /// </param>
    // A tab's VNC button: the viewer connects to the tab's loopback tunnel port.
    public LaunchResult LaunchVnc(
        uint vncPort,
        string? vncPassword,
        string? vncUsername = null,
        string credentialPageName = "Credentials") =>
        LaunchVnc("127.0.0.1", vncPort, vncPassword, vncUsername, credentialPageName);

    // 2026-09-10 (v7.11.1): opens the viewer at a given host, for a copy
    // station reached directly instead of through the SSH tunnel.
    public LaunchResult LaunchVnc(
        string host,
        uint vncPort,
        string? vncPassword,
        string? vncUsername = null,
        string credentialPageName = "Credentials")
    {
        if (string.IsNullOrWhiteSpace(vncPassword))
        {
            MessageRequested?.Invoke($"Enter a VNC password on the {credentialPageName} page first.", "VNC Password Required", false);
            return LaunchResult.Failed;
        }

        if (VncLaunched && ConfirmAction?.Invoke("VNC Already Launched",
            "A VNC session was already launched from this tab.\n\nLaunch again?") == false)
            return LaunchResult.SkippedByUser;

        CleanupTempVnc();

        try
        {
            var encPassword = Services.VncPasswordEncoder.Encode(vncPassword);
            var tempDir = Path.Combine(Path.GetTempPath(), "TheConnector");
            Directory.CreateDirectory(tempDir);
            var tempPath = Path.Combine(tempDir, $"vnc-{vncPort}-{Guid.NewGuid():N}.vnc");

            using (var writer = new StreamWriter(tempPath))
            {
                writer.WriteLine("[connection]");
                writer.WriteLine($"host={host}");
                writer.WriteLine($"port={vncPort}");
                writer.WriteLine($"password={encPassword}");
                // 2026-09-09 (v7.10.0): only emitted when configured — an empty
                // username= line confuses viewers that do read the key.
                if (!string.IsNullOrWhiteSpace(vncUsername))
                {
                    writer.WriteLine($"username={vncUsername.Trim()}");
                }
                writer.WriteLine("[options]");
                writer.WriteLine("use_encoding_1=1");
                writer.WriteLine("copyrect=1");
                writer.WriteLine("viewonly=0");
                writer.WriteLine("fullscreen=0");
                writer.WriteLine("8bit=0");
                writer.WriteLine("shared=1");
                writer.WriteLine("belldeiconify=0");
                writer.WriteLine("disableclipboard=0");
                writer.WriteLine("swapmouse=0");
                writer.WriteLine("fitwindow=1");
                writer.WriteLine("cursorshape=1");
                writer.WriteLine("noremotecursor=0");
                writer.WriteLine("preferred_encoding=7");
                writer.WriteLine("compresslevel=-1");
                writer.WriteLine("quality=6");
                writer.WriteLine("localcursor=1");
                writer.WriteLine("scale_den=1");
                writer.WriteLine("scale_num=1");
                writer.WriteLine("local_cursor_shape=1");
            }
            CurrentUserFileAcl.TryApplyToFile(tempPath, "VNC session file");

            _lastTempVncPath = tempPath;
            // The bundled viewer takes the session file the way TightVNC's own
            // .vnc association passes it: -optionsfile="<file>".
            var viewer = VncViewerPathProviderForTest();
            var startInfo = viewer is null
                ? new ProcessStartInfo { FileName = tempPath, UseShellExecute = true }
                : new ProcessStartInfo { FileName = viewer, Arguments = $"-optionsfile=\"{tempPath}\"", UseShellExecute = false };
            if (!LaunchProcess(startInfo, "VNC Launch Failed"))
            {
                CleanupTempVnc();
                return LaunchResult.Failed;
            }

            VncLaunched = true;

            // Delete the temp file shortly after the viewer has had time to read it.
            // Capture tempPath in the closure — _lastTempVncPath may be overwritten
            // by a rapid re-launch before the deferred cleanup fires.
            var pathToClean = tempPath;
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
            {
                try { if (File.Exists(pathToClean)) File.Delete(pathToClean); }
                catch { /* best-effort */ }
            });
            return LaunchResult.Launched;
        }
        catch (Exception ex)
        {
            MessageRequested?.Invoke($"Failed to generate VNC session file: {ex.Message}", "VNC Launch Failed", true);
            return LaunchResult.Failed;
        }
    }

    private void CleanupTempVnc()
    {
        if (_lastTempVncPath != null)
        {
            try { if (File.Exists(_lastTempVncPath)) File.Delete(_lastTempVncPath); }
            catch { /* best-effort */ }
            _lastTempVncPath = null;
        }
    }

    // ── SFCS ─────────────────────────────────────────────────────────

    /// <summary>
    /// Host-based SFCS launcher for the v6.6.0 multi-tab loopback alias model.
    /// Each connected tab gets its own 127.64.x.y alias bound to the SFCS
    /// fixed local ports 80 and 8080, so the launch URL is just
    /// http://{sfcsHost}/ and the SFCS frontend's :8080 follow-up traffic
    /// naturally lands on the same alias. Validation refuses anything that
    /// isn't a parseable loopback IP — this is a launcher for our own
    /// per-tab listeners, not an arbitrary URL opener.
    /// </summary>
    public void LaunchSfcs(string sfcsHost)
    {
        // Validate: must parse as an IP and must be loopback. Refusing
        // non-loopback hosts means a corrupted / malicious SfcsHost can't
        // turn LaunchSfcs into a generic browser shell — important because
        // the SfcsHost field is plumbed through PortManager / TunnelPorts /
        // ConnectionContext and crosses several boundaries before landing
        // here.
        if (!System.Net.IPAddress.TryParse(sfcsHost, out var parsed) ||
            !System.Net.IPAddress.IsLoopback(parsed))
        {
            MessageRequested?.Invoke(
                $"SFCS host '{sfcsHost}' is not a loopback IP — refusing to launch.",
                "SFCS Launch Failed",
                true);
            return;
        }

        // Default :80 omitted from the URL on purpose — keeps the user-visible
        // address shape close to how SFCS expects to run and avoids exposing
        // the implementation detail that we're listening on a fixed port.
        LaunchProcess(
            new ProcessStartInfo { FileName = $"http://{sfcsHost}/", UseShellExecute = true },
            "SFCS Launch Failed");
    }

    // ── SSH Shell ────────────────────────────────────────────────────

    public void LaunchSshShell(string user, string host, uint? port, string errorTitle, string? hostKeyAlias = null)
    {
        var sshPath = SshExePathProviderForTest();
        if (sshPath is null)
        {
            MessageRequested?.Invoke("OpenSSH client (ssh.exe) is not available. Install/enable Windows OpenSSH Client.", "SSH Missing", true);
            return;
        }

        // Validate user/host to prevent command injection. Only allow characters
        // that are safe for SSH target strings — reject anything suspicious.
        static bool IsValidSshUser(string value) =>
            !string.IsNullOrWhiteSpace(value) &&
            value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '@');

        // Host allows colons for IPv6 addresses (e.g., fe80::1)
        static bool IsValidSshHost(string value) =>
            !string.IsNullOrWhiteSpace(value) &&
            value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ':');

        static bool IsValidSshOptionValue(string value) =>
            !string.IsNullOrWhiteSpace(value) &&
            value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '[' or ']');

        if (!IsValidSshUser(user) ||
            !IsValidSshHost(host) ||
            (!string.IsNullOrWhiteSpace(hostKeyAlias) && !IsValidSshOptionValue(hostKeyAlias)))
        {
            MessageRequested?.Invoke(
                "Username or host contains invalid characters.", errorTitle, true);
            return;
        }

        var sshPort = port.HasValue ? checked((int)port.Value) : 22;
        if (!SkipHostKeyPreflightForTest && _hostKeyVerifier is not null)
        {
            var identity = string.IsNullOrWhiteSpace(hostKeyAlias)
                ? SshHostKeyIdentity.ForEndpoint(host, sshPort, host)
                : new SshHostKeyIdentity(host, sshPort, hostKeyAlias, hostKeyAlias);

            if (_hostKeyVerifier.HasKnownHostEntry(identity))
            {
                NetLog.Info(
                    NetLogCategory.Ssh,
                    null,
                    "hostkey.scan.skipped.known_host_existing",
                    fields: new Dictionary<string, object?>
                    {
                        ["host"] = identity.NetworkHost,
                        ["port"] = identity.NetworkPort,
                        ["known_host"] = identity.KnownHostName,
                    });
            }
            else
            {
                try
                {
                    var scanned = _hostKeyScanner.Scan(host, sshPort);
                    if (scanned.Count == 0)
                    {
                        MessageRequested?.Invoke("Could not read an SSH host key from the server.", errorTitle, true);
                        return;
                    }

                    var trusted = scanned.Any(key => _hostKeyVerifier.Verify(identity, key, allowPrompt: true).Trusted);
                    if (!trusted)
                    {
                        MessageRequested?.Invoke("SSH host key was not trusted.", errorTitle, true);
                        return;
                    }
                }
                catch (Exception ex) when (_hostKeyVerifier.HasKnownHostEntry(identity))
                {
                    NetLog.Warn(
                        NetLogCategory.Ssh,
                        null,
                        "hostkey.scan.fail.known_host_existing",
                        ex.Message,
                        fields: new Dictionary<string, object?>
                        {
                            ["host"] = identity.NetworkHost,
                            ["port"] = identity.NetworkPort,
                            ["known_host"] = identity.KnownHostName,
                        });
                }
                catch (Exception ex)
                {
                    MessageRequested?.Invoke($"SSH host key preflight failed: {ex.Message}", errorTitle, true);
                    return;
                }
            }
        }

        // -F NUL: skip the user's ~/.ssh/config entirely. Windows OpenSSH runs
        // a strict-permission check on the config file before it connects; an
        // orphan ACE on that file (Windows Update / MSA / MDM leftovers — SID
        // prefix that no longer resolves on the current install) aborts the
        // whole launch with "Bad owner or permissions". By skipping the config
        // we skip the check, and the app-owned shell no longer depends on the
        // user's profile ACL state. Customers without admin rights can't
        // always repair their own ACLs, so do not rely on that path.
        // Known-hosts checking still uses The Connector's app-private
        // known_hosts file; do not point UserKnownHostsFile at NUL here.
        // -F must come before -o flags for older ssh.exe builds that parse
        // strictly left-to-right.
        var knownHostsPath = SshKnownHostsStore.DefaultKnownHostsPath;
        // Encode the PowerShell program for transport, but also quote every
        // executable/argument value inside that program. EncodedCommand alone
        // does not make interpolated PowerShell source safe: an apostrophe or
        // metacharacter in an executable/profile path would otherwise be parsed
        // after decoding.
        var script = BuildSshPowerShellScript(
            sshPath,
            user,
            host,
            port,
            hostKeyAlias,
            knownHostsPath);
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

        LaunchProcess(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoExit -EncodedCommand {encoded}",
            UseShellExecute = true
        }, errorTitle);
    }

    internal static string BuildSshPowerShellScript(
        string sshPath,
        string user,
        string host,
        uint? port,
        string? hostKeyAlias,
        string knownHostsPath)
    {
        static string QuoteLiteral(string value) => $"'{value.Replace("'", "''")}'";

        var arguments = new List<string> { "-F", "NUL" };
        if (port.HasValue)
        {
            arguments.Add("-p");
            arguments.Add(port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(hostKeyAlias))
        {
            arguments.Add("-o");
            arguments.Add($"HostKeyAlias={hostKeyAlias}");
        }
        arguments.Add("-o");
        arguments.Add($"UserKnownHostsFile={knownHostsPath}");
        arguments.Add("-o");
        arguments.Add("StrictHostKeyChecking=yes");
        arguments.Add("-o");
        arguments.Add("CheckHostIP=no");
        arguments.Add($"{user}@{host}");

        return $"& {QuoteLiteral(sshPath)} {string.Join(" ", arguments.Select(QuoteLiteral))}";
    }

    // ── Router ───────────────────────────────────────────────────────

    public void LaunchRouter(string targetIp)
    {
        // Bracket IPv6 addresses for valid URL syntax: https://[::1]:9443
        var host = targetIp.Contains(':') ? $"[{targetIp}]" : targetIp;
        LaunchProcess(new ProcessStartInfo
        {
            FileName = $"https://{host}:{NetworkConstants.RouterHttpsPort}",
            UseShellExecute = true
        }, "Router Launch Failed");
    }

    // ── Logs Folder ──────────────────────────────────────────────────

    // Worst-case UI wait for the (possibly network-share) folder probe before falling back.
    private static readonly TimeSpan LogsProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Result of the off-thread filesystem probe used by the Logs button.</summary>
    private sealed record LogsProbe(
        string? BasePath, string? FtpWarning, bool TailExists, bool TodayExists,
        bool IsWindowsTail, string? TailPath, string? TodayPath);

    /// <summary>
    /// Runs <paramref name="work"/> on the ThreadPool but returns <paramref name="onTimeout"/>
    /// if it does not finish (or throws) within <paramref name="timeout"/>. Used to keep
    /// network-share filesystem probes off the UI thread with a bounded wait. Internal for tests.
    /// </summary>
    internal static async Task<T> RunBoundedAsync<T>(Func<T> work, TimeSpan timeout, T onTimeout)
    {
        var task = Task.Run(work);
        var completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        if (completed != task) return onTimeout;       // timed out — abandon (bg task finishes)
        try { return await task.ConfigureAwait(false); } catch { return onTimeout; }
    }

    /// <summary>
    /// Opens the per-tail logs folder. All filesystem probing (which can hit a slow/offline
    /// network share) runs on a bounded background task; prompts/opens run on the UI thread.
    /// Replaces the old synchronous OpenLogsFolder, whose Directory.Exists calls could freeze
    /// the UI on a dead share.
    /// </summary>
    public async Task OpenLogsFolderAsync(string tail, bool isWindowsTail, string? ftpLocalPath)
    {
        var probe = await RunBoundedAsync<LogsProbe?>(() =>
        {
            var basePath = FtpLauncher.GetLocalPathIfExists(ftpLocalPath, "FTP", out var ftpWarning);
            if (string.IsNullOrWhiteSpace(basePath))
                return new LogsProbe(null, ftpWarning, false, false, isWindowsTail, null, null);

            var tailSegment = FtpLauncher.SanitizePathSegment(tail, "Tail");
            var tailPath = Path.Combine(basePath, tailSegment);
            var tailExists = Directory.Exists(tailPath);

            if (!isWindowsTail)
                return new LogsProbe(basePath, ftpWarning, tailExists, false, false, tailPath, null);

            var todayFolder = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var todayPath = Path.Combine(tailPath, todayFolder);
            var todayExists = tailExists && Directory.Exists(todayPath);
            return new LogsProbe(basePath, ftpWarning, tailExists, todayExists, true, tailPath, todayPath);
        }, LogsProbeTimeout, onTimeout: null);

        if (probe is null)
        {
            MessageRequested?.Invoke(
                "The FTP/Logs local folder is not responding (it may be on a slow or offline network share).",
                "Logs Folder Timed Out", false);
            return;
        }

        if (probe.FtpWarning != null)
            MessageRequested?.Invoke(probe.FtpWarning, "FTP Local Folder Missing", false);
        if (string.IsNullOrWhiteSpace(probe.BasePath)) return;

        if (!probe.IsWindowsTail)
        {
            if (probe.TailExists) { OpenFolder(probe.TailPath!); return; }
            OpenFolder(probe.BasePath);
            MessageRequested?.Invoke($"No folder found for '{tail}'.\n\nLaunch FTP to create a folder.",
                "Tail Folder Missing", false);
            return;
        }

        // Windows tail
        var today = Path.GetFileName(probe.TodayPath!);
        if (!probe.TailExists)
        {
            ConfirmCreateFolder?.Invoke(
                $"No log folder exists for '{tail}'.\n\nCreate folder with today's date ({today})?",
                "Create Log Folder",
                () => CreateAndOpenFolder(probe.TodayPath!),
                () => OpenFolder(probe.BasePath));
            return;
        }
        if (probe.TodayExists) { OpenFolder(probe.TodayPath!); return; }
        ConfirmCreateFolder?.Invoke(
            $"Create today's log folder ({today}) for '{tail}'?",
            "Create Date Folder",
            () => CreateAndOpenFolder(probe.TodayPath!),
            () => OpenFolder(probe.TailPath!));
    }

    /// <summary>Raised for folder creation confirmation. Args: (message, title, onYes, onNo).</summary>
    public event Action<string, string, Action, Action>? ConfirmCreateFolder;

    private void CreateAndOpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            OpenFolder(path);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to create log folder", ex);
            MessageRequested?.Invoke($"Failed to create folder:\n{ex.Message}", "Folder Creation Error", true);
        }
    }

    // ── Reset ────────────────────────────────────────────────────────

    public void Reset()
    {
        VncLaunched = false;
        _vncService.Reset();
        CleanupTempVnc();
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private bool LaunchProcess(ProcessStartInfo psi, string errorTitle)
    {
        return _processLauncher.LaunchProcess(psi, errorTitle);
    }

    private void OpenFolder(string path)
    {
        _processLauncher.OpenFolder(path);
    }
}

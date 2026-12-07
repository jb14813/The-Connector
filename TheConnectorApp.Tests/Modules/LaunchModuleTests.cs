using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

public class LaunchModuleTests : IDisposable
{
    private readonly List<LaunchModule> _createdModules = new();
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        $"TheConnector-LaunchModuleTests-{Guid.NewGuid():N}");

    public LaunchModuleTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    private (LaunchModule Module, TestProcessStarter Launcher, MessagingModule Messenger) Create()
    {
        using var sshMgr = new SshConnectionManager();
        var vncSvc = new VncService(sshMgr);
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new TestProcessStarter();
        var module = new LaunchModule(vncSvc, new ProcessLauncherModule(messenger, launcher.Start));
        _createdModules.Add(module);
        return (module, launcher, messenger);
    }

    public void Dispose()
    {
        foreach (var module in _createdModules)
        {
            module.Reset();
        }

        Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void LaunchVnc_NoPassword_ReturnsFailed()
    {
        var (module, launcher, _) = Create();
        string? capturedMsg = null;
        module.MessageRequested += (msg, _, _) => capturedMsg = msg;

        var result = module.LaunchVnc(5900, null);

        Assert.Equal(LaunchResult.Failed, result);
        Assert.Contains("VNC password", capturedMsg);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public void LaunchVnc_EmptyPassword_ReturnsFailed()
    {
        var (module, launcher, _) = Create();
        string? capturedMsg = null;
        module.MessageRequested += (msg, _, _) => capturedMsg = msg;

        var result = module.LaunchVnc(5900, "  ");

        Assert.Equal(LaunchResult.Failed, result);
        Assert.Contains("VNC password", capturedMsg);
        Assert.Empty(launcher.Calls);
    }

    [Fact]
    public void LaunchVnc_WithPassword_RecordsLaunchAndSetsFlag()
    {
        var (module, launcher, _) = Create();

        var result = module.LaunchVnc(5900, "secret");

        Assert.Equal(LaunchResult.Launched, result);
        Assert.True(module.VncLaunched);
        Assert.Single(launcher.Calls);
        Assert.Contains(".vnc", launcher.Calls[0].FileName);
    }

    [Fact]
    public void LaunchVnc_ToAStationHost_WritesThatHostAndPort()
    {
        var (module, launcher, _) = Create();

        var result = module.LaunchVnc("192.0.2.61", 5900, "secret", "lab");

        Assert.Equal(LaunchResult.Launched, result);
        var session = File.ReadAllText(Assert.Single(launcher.Calls).FileName);
        Assert.Contains("host=192.0.2.61", session);
        Assert.Contains("port=5900", session);
        Assert.Contains("username=lab", session);
        Assert.DoesNotContain("host=127.0.0.1", session);
    }

    [Fact]
    public void LaunchVnc_ToATunnelPort_StillUsesLoopback()
    {
        var (module, launcher, _) = Create();

        module.LaunchVnc(15900, "secret");

        var session = File.ReadAllText(Assert.Single(launcher.Calls).FileName);
        Assert.Contains("host=127.0.0.1", session);
        Assert.Contains("port=15900", session);
    }

    [Fact]
    public void LaunchVnc_ViewerStartFails_DeletesCredentialFileImmediately()
    {
        using var sshMgr = new SshConnectionManager();
        var vncService = new VncService(sshMgr);
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        string? attemptedPath = null;
        var module = new LaunchModule(
            vncService,
            new ProcessLauncherModule(messenger, startInfo =>
            {
                attemptedPath = startInfo.FileName;
                throw new InvalidOperationException("viewer start failed");
            }));
        _createdModules.Add(module);

        var result = module.LaunchVnc(5900, "secret");

        Assert.Equal(LaunchResult.Failed, result);
        Assert.False(module.VncLaunched);
        Assert.NotNull(attemptedPath);
        Assert.False(File.Exists(attemptedPath));
    }

    [Fact]
    public void LaunchVnc_WithTheBundledViewer_StartsItOnTheSessionFile()
    {
        var (module, launcher, _) = Create();
        var viewer = Path.Combine(_tempRoot, "tightvnc", "tvnviewer.exe");
        module.VncViewerPathProviderForTest = () => viewer;

        var result = module.LaunchVnc(5900, "secret");

        Assert.Equal(LaunchResult.Launched, result);
        var call = Assert.Single(launcher.Calls);
        Assert.Equal(viewer, call.FileName);
        Assert.False(Assert.Single(launcher.StartInfos).UseShellExecute);
        // The same form TightVNC's own .vnc file association uses: -optionsfile="<file>".
        var arguments = Assert.IsType<string>(call.Arguments);
        Assert.StartsWith("-optionsfile=\"", arguments, StringComparison.Ordinal);
        Assert.EndsWith("\"", arguments, StringComparison.Ordinal);
        var sessionPath = arguments["-optionsfile=\"".Length..^1];
        Assert.EndsWith(".vnc", sessionPath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("host=127.0.0.1", File.ReadAllText(sessionPath));
    }

    [Fact]
    public void LaunchVnc_WithoutTheBundledViewer_OpensTheSessionFileWithItsDefaultProgram()
    {
        var (module, launcher, _) = Create();
        module.VncViewerPathProviderForTest = () => null;

        var result = module.LaunchVnc(5900, "secret");

        Assert.Equal(LaunchResult.Launched, result);
        var call = Assert.Single(launcher.Calls);
        Assert.EndsWith(".vnc", call.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.True(Assert.Single(launcher.StartInfos).UseShellExecute);
    }

    [Fact]
    public void FindBundledVncViewer_ViewerInTheTightvncFolder_ReturnsItsPath()
    {
        var viewer = Path.Combine(_tempRoot, "tightvnc", "tvnviewer.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(viewer)!);
        File.WriteAllBytes(viewer, Array.Empty<byte>());

        Assert.Equal(viewer, LaunchModule.FindBundledVncViewer(_tempRoot));
    }

    [Fact]
    public void FindBundledVncViewer_NoTightvncFolder_ReturnsNull()
    {
        Assert.Null(LaunchModule.FindBundledVncViewer(_tempRoot));
    }

    [Fact]
    public void LaunchVnc_SamePortAcrossTabs_UsesIndependentSessionFiles()
    {
        var (firstModule, firstLauncher, _) = Create();
        var (secondModule, secondLauncher, _) = Create();

        try
        {
            Assert.Equal(LaunchResult.Launched, firstModule.LaunchVnc(5901, "first-secret"));
            Assert.Equal(LaunchResult.Launched, secondModule.LaunchVnc(5901, "second-secret"));

            var firstPath = Assert.Single(firstLauncher.Calls).FileName;
            var secondPath = Assert.Single(secondLauncher.Calls).FileName;
            Assert.NotEqual(firstPath, secondPath);
            Assert.True(File.Exists(firstPath));
            Assert.True(File.Exists(secondPath));

            firstModule.Reset();

            Assert.False(File.Exists(firstPath));
            Assert.True(File.Exists(secondPath));
        }
        finally
        {
            firstModule.Reset();
            secondModule.Reset();
        }
    }

    [Fact]
    public void LaunchVnc_SecondLaunch_CancelReturnsSkipped()
    {
        var (module, _, _) = Create();
        module.LaunchVnc(5900, "secret");
        Assert.True(module.VncLaunched);

        module.ConfirmAction = (_, _) => false;
        var result = module.LaunchVnc(5900, "secret");

        Assert.Equal(LaunchResult.SkippedByUser, result);
    }

    [Fact]
    public void LaunchVnc_SecondLaunch_ConfirmRelaunches()
    {
        var (module, launcher, _) = Create();
        module.LaunchVnc(5900, "secret");
        Assert.Single(launcher.Calls);

        module.ConfirmAction = (_, _) => true;
        var result = module.LaunchVnc(5900, "secret");

        Assert.Equal(LaunchResult.Launched, result);
        Assert.Equal(2, launcher.Calls.Count);
    }

    [Fact]
    public async Task Reset_ClearsReadyAndLaunchState()
    {
        using var sshMgr = new SshConnectionManager();
        var vncService = new VncService(
            sshMgr,
            probe: (_, _, _, _) => Task.FromResult(true),
            delay: null);
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new TestProcessStarter();
        var module = new LaunchModule(
            vncService,
            new ProcessLauncherModule(messenger, launcher.Start));
        _createdModules.Add(module);
        var readyChanges = new List<bool>();
        module.VncReadyChanged += readyChanges.Add;

        await module.WarmUpVncAsync(CancellationToken.None, 5900);
        Assert.Equal(LaunchResult.Launched, module.LaunchVnc(5900, "secret"));
        Assert.True(module.VncReady);
        Assert.True(module.VncLaunched);
        Assert.Equal([true], readyChanges);

        module.Reset();

        Assert.False(module.VncReady);
        Assert.False(module.VncLaunched);
        Assert.Equal([true, false], readyChanges);
    }

    // 2026-09-11 (v8.0.1): the connect-time warm-up hands the copy-station
    // choice on to VncService, which then starts a network-reachable server.
    [Fact]
    public async Task WarmUpVncAsync_ListenOnNetwork_StartsTheNetworkVncServer()
    {
        var runner = new RecordingVncRunner();
        var vncService = new VncService(
            runner,
            // Not responding before the start, responding on the first poll after it.
            probe: (_, attempt, _, _) => Task.FromResult(attempt == 1),
            delay: (_, _) => Task.CompletedTask);
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var module = new LaunchModule(
            vncService,
            new ProcessLauncherModule(messenger, new TestProcessStarter().Start));
        _createdModules.Add(module);

        await module.WarmUpVncAsync(CancellationToken.None, 5901, listenOnNetwork: true);

        Assert.Equal(
            ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin; vncserver :1"],
            runner.Commands);
    }

    // Records the VNC start command instead of sending it over SSH.
    private sealed class RecordingVncRunner : IVncCommandRunner
    {
        public string? TabSlug => "tab-copy";
        public List<string> Commands { get; } = new();

        public Task<(bool Success, string Error, string Output)> RunCommandAsync(
            string command,
            string? input = null,
            CancellationToken ct = default)
        {
            Commands.Add(command);
            return Task.FromResult((true, string.Empty, "started"));
        }
    }

    // ── T11 (v6.6.0 SFCS multi-tab plan) ─────────────────────────────
    // Catches a regression where the new host-based LaunchSfcs(string)
    // overload builds the wrong URL — e.g. forgetting the trailing slash,
    // re-introducing :80, or pointing at the launcher's hard-coded
    // 127.0.0.1 instead of the per-tab alias. Plan §"Detailed Code Plan"
    // 6: launch URL is exactly http://{sfcsHost}/.
    [Fact]
    public void LaunchSfcs_Host_RecordsLaunchWithCorrectUrl()
    {
        var (module, launcher, _) = Create();

        module.LaunchSfcs("127.64.1.10");

        Assert.Single(launcher.Calls);
        Assert.Equal("http://127.64.1.10/", launcher.Calls[0].FileName);
    }

    // ── T12 (v6.6.0 SFCS multi-tab plan) ─────────────────────────────
    // Catches a regression where LaunchSfcs(string) becomes a generic URL
    // launcher — a corrupted SfcsHost (or upstream bug that lets a
    // non-loopback IP through) must be refused with a user-visible
    // message and zero launched processes.
    [Fact]
    public void LaunchSfcs_Host_RejectsNonLoopbackHost()
    {
        var (module, launcher, _) = Create();
        string? capturedMsg = null;
        module.MessageRequested += (msg, _, _) => capturedMsg = msg;

        module.LaunchSfcs("8.8.8.8");

        Assert.Empty(launcher.Calls);
        Assert.NotNull(capturedMsg);
    }

    [Fact]
    public void LaunchRouter_RecordsLaunchWithCorrectUrl()
    {
        var (module, launcher, _) = Create();

        module.LaunchRouter("192.168.1.1");

        Assert.Single(launcher.Calls);
        Assert.Equal("https://192.168.1.1:9443", launcher.Calls[0].FileName);
    }

    [Fact]
    public async Task OpenLogsFolderAsync_NonWindowsTailFolderExists_OpensTailFolder()
    {
        var basePath = CreateTestDirectory("logs-existing-tail");
        var tailPath = Directory.CreateDirectory(Path.Combine(basePath, "N123AA")).FullName;
        var (module, launcher, _) = Create();
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.OpenLogsFolderAsync("N123AA", isWindowsTail: false, basePath);

        AssertOpenFolder(launcher, tailPath);
        Assert.Empty(messages);
    }

    [Fact]
    public async Task OpenLogsFolderAsync_NonWindowsTailFolderMissing_OpensBaseAndExplainsFallback()
    {
        var basePath = CreateTestDirectory("logs-missing-tail");
        var (module, launcher, _) = Create();
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.OpenLogsFolderAsync("N404AA", isWindowsTail: false, basePath);

        AssertOpenFolder(launcher, basePath);
        var message = Assert.Single(messages);
        Assert.Equal("No folder found for 'N404AA'.\n\nLaunch FTP to create a folder.", message.Message);
        Assert.Equal("Tail Folder Missing", message.Title);
        Assert.False(message.IsError);
    }

    [Fact]
    public async Task OpenLogsFolderAsync_WindowsTailMissing_YesCreatesAndOpensTodayFolder()
    {
        var basePath = CreateTestDirectory("logs-windows-missing-tail");
        var before = DateOnly.FromDateTime(DateTime.Now);
        var (module, launcher, _) = Create();
        (string Message, string Title, Action OnYes, Action OnNo)? prompt = null;
        module.ConfirmCreateFolder += (message, title, onYes, onNo) =>
            prompt = (message, title, onYes, onNo);

        await module.OpenLogsFolderAsync("N555AA", isWindowsTail: true, basePath);
        var after = DateOnly.FromDateTime(DateTime.Now);

        Assert.Empty(launcher.Calls);
        var captured = Assert.NotNull(prompt);
        Assert.Equal("Create Log Folder", captured.Title);
        Assert.Contains("No log folder exists for 'N555AA'.", captured.Message);

        captured.OnYes();

        var openedPath = AssertOpenFolderUnder(launcher, Path.Combine(basePath, "N555AA"));
        Assert.True(Directory.Exists(openedPath));
        AssertDateFolderMatchesExecutionWindow(openedPath, before, after);
    }

    [Fact]
    public async Task OpenLogsFolderAsync_WindowsTodayMissing_NoOpensTailWithoutCreatingDateFolder()
    {
        var basePath = CreateTestDirectory("logs-windows-missing-today");
        var tailPath = Directory.CreateDirectory(Path.Combine(basePath, "N777AA")).FullName;
        var beforeChildren = Directory.GetDirectories(tailPath);
        var (module, launcher, _) = Create();
        (string Message, string Title, Action OnYes, Action OnNo)? prompt = null;
        module.ConfirmCreateFolder += (message, title, onYes, onNo) =>
            prompt = (message, title, onYes, onNo);

        await module.OpenLogsFolderAsync("N777AA", isWindowsTail: true, basePath);

        var captured = Assert.NotNull(prompt);
        Assert.Equal("Create Date Folder", captured.Title);
        Assert.Empty(launcher.Calls);

        captured.OnNo();

        AssertOpenFolder(launcher, tailPath);
        Assert.Equal(beforeChildren, Directory.GetDirectories(tailPath));
    }

    [Fact]
    public async Task OpenLogsFolderAsync_WindowsTodayExists_UsesInvariantGregorianFolder()
    {
        var basePath = CreateTestDirectory("logs-windows-today");
        var tailPath = Directory.CreateDirectory(Path.Combine(basePath, "N888AA")).FullName;
        var before = DateOnly.FromDateTime(DateTime.Now);
        Directory.CreateDirectory(Path.Combine(
            tailPath,
            before.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
        Directory.CreateDirectory(Path.Combine(
            tailPath,
            before.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
        var (module, launcher, _) = Create();
        var promptCount = 0;
        module.ConfirmCreateFolder += (_, _, _, _) => promptCount++;

        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            await module.OpenLogsFolderAsync("N888AA", isWindowsTail: true, basePath);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        var after = DateOnly.FromDateTime(DateTime.Now);
        var openedPath = AssertOpenFolderUnder(launcher, tailPath);
        AssertDateFolderMatchesExecutionWindow(openedPath, before, after);
        Assert.Equal(0, promptCount);
    }

    [Fact]
    public async Task OpenLogsFolderAsync_ConfiguredBaseMissing_ReportsWarningWithoutLaunching()
    {
        var missingPath = Path.Combine(_tempRoot, "missing-base");
        var (module, launcher, _) = Create();
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));

        await module.OpenLogsFolderAsync("N999AA", isWindowsTail: false, missingPath);

        Assert.Empty(launcher.Calls);
        var message = Assert.Single(messages);
        Assert.Equal($"Configured FTP local folder was not found:\n{missingPath}", message.Message);
        Assert.Equal("FTP Local Folder Missing", message.Title);
        Assert.False(message.IsError);
    }

    [Fact]
    public async Task RunBoundedAsync_WorkCompletesInTime_ReturnsValue()
    {
        var result = await LaunchModule.RunBoundedAsync(
            () => 42,
            TimeSpan.FromSeconds(2),
            onTimeout: -1);

        Assert.Equal(42, result);
    }

    [Fact(Timeout = 10000)]
    public async Task RunBoundedAsync_WorkExceedsDeadline_ReturnsFallbackAndLeavesNoBlockedWorker()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var boundedTask = LaunchModule.RunBoundedAsync(
                () =>
                {
                    entered.Set();
                    try
                    {
                        Assert.True(release.Wait(TimeSpan.FromSeconds(3)), "Timed out releasing bounded work.");
                        return 42;
                    }
                    finally
                    {
                        completed.TrySetResult();
                    }
                },
                TimeSpan.FromMilliseconds(30),
                onTimeout: -1);

            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "Bounded work was not scheduled.");
            var result = await boundedTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(-1, result);
        }
        finally
        {
            release.Set();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task RunBoundedAsync_WorkThrows_ReturnsFallback()
    {
        var result = await LaunchModule.RunBoundedAsync<int>(
            () => throw new IOException("network share failed"),
            TimeSpan.FromSeconds(1),
            onTimeout: -1);

        Assert.Equal(-1, result);
    }

    // ── SSH Shell injection tests ─────────────────────────────────

    [Fact]
    public void BuildSshPowerShellScript_QuotesPathsAndArgumentsAsData()
    {
        const string sshPath = @"C:\Tools\O'Brien; throw 'injected'; #\ssh.exe";
        const string knownHostsPath = @"C:\Users\A $profile\known hosts";

        var script = LaunchModule.BuildSshPowerShellScript(
            sshPath,
            user: "admin",
            host: "10.1.2.3",
            port: 2222,
            hostKeyAlias: "theconnector-ccs-tab-a",
            knownHostsPath);

        Assert.Equal(
            "& 'C:\\Tools\\O''Brien; throw ''injected''; #\\ssh.exe' " +
            "'-F' 'NUL' '-p' '2222' " +
            "'-o' 'HostKeyAlias=theconnector-ccs-tab-a' " +
            "'-o' 'UserKnownHostsFile=C:\\Users\\A $profile\\known hosts' " +
            "'-o' 'StrictHostKeyChecking=yes' " +
            "'-o' 'CheckHostIP=no' 'admin@10.1.2.3'",
            script);
    }

    [Fact]
    public void LaunchSshShell_WhenSshClientIsMissing_ReportsFailureWithoutPreflightOrLaunch()
    {
        using var sshMgr = new SshConnectionManager();
        var verifier = new SequencedKnownHostVerifier(true);
        var scanner = new CountingHostKeyScanner();
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new TestProcessStarter();
        var module = new LaunchModule(
            new VncService(sshMgr),
            new ProcessLauncherModule(messenger, launcher.Start),
            verifier,
            scanner);
        var providerCalls = 0;
        module.SshExePathProviderForTest = () =>
        {
            providerCalls++;
            return null;
        };
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        Assert.Equal(1, providerCalls);
        Assert.Empty(verifier.KnownHostChecks);
        Assert.Equal(0, verifier.VerifyCalls);
        Assert.Empty(scanner.Attempts);
        Assert.Empty(launcher.Calls);
        Assert.Equal(
            [(
                "OpenSSH client (ssh.exe) is not available. Install/enable Windows OpenSSH Client.",
                "SSH Missing",
                true)],
            messages);
    }

    [Theory]
    [InlineData("user;calc", "192.168.1.1", null)]   // semicolon
    [InlineData("user|calc", "192.168.1.1", null)]   // pipe
    [InlineData("user&calc", "192.168.1.1", null)]   // ampersand
    [InlineData("user$(calc)", "192.168.1.1", null)] // subshell
    [InlineData("user", "host;calc", null)]          // hostile host
    [InlineData("user\"calc", "192.168.1.1", null)]  // double quote
    [InlineData("user`calc", "192.168.1.1", null)]   // backtick
    [InlineData("", "192.168.1.1", null)]            // empty user
    [InlineData("user", "", null)]                   // empty host
    [InlineData("user", "192.168.1.1", "alias;calc")]
    [InlineData("user", "192.168.1.1", "alias'calc")]
    public void LaunchSshShell_RejectsHostileInputs(string user, string host, string? hostKeyAlias)
    {
        var (module, launcher, _) = Create();
        module.SshExePathProviderForTest = () => "ssh.exe";
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell(user, host, null, "Test", hostKeyAlias);

        Assert.Empty(launcher.StartInfos);
        Assert.Collection(
            messages,
            message =>
            {
                Assert.Equal("Username or host contains invalid characters.", message.Message);
                Assert.Equal("Test", message.Title);
                Assert.True(message.IsError);
            });
    }

    [Theory]
    [InlineData("admin", "192.168.1.1", null)]
    [InlineData("root", "10.0.0.1", (uint)2222)]
    [InlineData("ccs_user", "aircraft-01.local", null)]
    [InlineData("user.name", "my-host", null)]
    public void LaunchSshShell_AcceptsValidInputs(string user, string host, uint? port)
    {
        var (module, launcher, _) = Create();
        module.SkipHostKeyPreflightForTest = true;
        module.SshExePathProviderForTest = () => "ssh.exe";
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell(user, host, port, "Test");

        Assert.Empty(messages);
        var startInfo = Assert.Single(launcher.StartInfos);
        Assert.Equal("powershell.exe", startInfo.FileName);
        Assert.True(startInfo.UseShellExecute);

        var script = DecodePowerShellCommand(startInfo.Arguments);
        Assert.EndsWith($"'{user}@{host}'", script, StringComparison.Ordinal);
        if (port.HasValue)
        {
            Assert.Contains($"'-p' '{port.Value}'", script, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("'-p'", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LaunchSshShell_DoesNotBypassKnownHosts()
    {
        var (module, launcher, _) = Create();
        module.SkipHostKeyPreflightForTest = true;
        module.SshExePathProviderForTest = () => "ssh.exe";

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        var script = DecodePowerShellCommand(launcher.Calls.Single().Arguments);
        Assert.DoesNotContain("StrictHostKeyChecking=no", script);
        Assert.DoesNotContain("UserKnownHostsFile=NUL", script);
        Assert.DoesNotContain("GlobalKnownHostsFile=NUL", script);
        Assert.DoesNotContain("UpdateHostKeys=no", script);
        Assert.Contains("StrictHostKeyChecking=yes", script);
        Assert.Contains("CheckHostIP=no", script);
        Assert.Contains("UserKnownHostsFile=", script);
    }

    [Fact]
    public void LaunchSshShell_WithAlias_AddsHostKeyAlias()
    {
        var (module, launcher, _) = Create();
        module.SkipHostKeyPreflightForTest = true;
        module.SshExePathProviderForTest = () => "ssh.exe";

        module.LaunchSshShell("admin", "127.0.0.1", 49152, "Test", "theconnector-ccs-abc123");

        var script = DecodePowerShellCommand(launcher.Calls.Single().Arguments);
        Assert.Contains("HostKeyAlias=theconnector-ccs-abc123", script);
    }

    [Fact]
    public void LaunchSshShell_WhenKnownHostExists_SkipsScannerAndUsesStrictKnownHosts()
    {
        var dir = CreateTestDirectory("known-host-existing");
        var knownHostsPath = Path.Combine(dir, "known_hosts");
        var store = new SshKnownHostsStore(knownHostsPath, sshKeygenPath: null);
        var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "10.1.2.3");
        store.Replace(
            identity,
            new SshHostKeyPresented("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIFAKE", "fake", null),
            DateTimeOffset.UtcNow);

        using var sshMgr = new SshConnectionManager();
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new TestProcessStarter();
        var verifier = new SshHostKeyVerifier(store, _ => SshHostKeyPromptDecision.Reject);
        var scanner = new CountingHostKeyScanner();
        var module = new LaunchModule(
            new VncService(sshMgr),
            new ProcessLauncherModule(messenger, launcher.Start),
            verifier,
            scanner);
        module.SshExePathProviderForTest = () => "ssh.exe";

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        Assert.Equal(0, scanner.Calls);
        var script = DecodePowerShellCommand(launcher.Calls.Single().Arguments);
        Assert.Contains("StrictHostKeyChecking=yes", script);
        Assert.Contains("UserKnownHostsFile=", script);
    }

    [Fact]
    public void LaunchSshShell_WhenScannerReturnsNoKeysWithoutKnownHost_ReportsFailureWithoutLaunching()
    {
        using var sshMgr = new SshConnectionManager();
        var scanner = new CountingHostKeyScanner();
        var (module, launcher, knownHostsPath) = CreateSshPreflightModule(
            "unknown-host-no-keys", sshMgr, scanner);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        Assert.Equal([("10.1.2.3", 22)], scanner.Attempts);
        Assert.Empty(launcher.Calls);
        Assert.Equal(
            [("Could not read an SSH host key from the server.", "Test", true)],
            messages);
        Assert.False(File.Exists(knownHostsPath));
    }

    [Fact]
    public void LaunchSshShell_WhenScannerThrowsWithoutKnownHost_ReportsFailureWithoutLaunching()
    {
        using var sshMgr = new SshConnectionManager();
        var scanner = new CountingHostKeyScanner((_, _) =>
            throw new InvalidOperationException("ssh-keyscan.exe timed out."));
        var (module, launcher, knownHostsPath) = CreateSshPreflightModule(
            "unknown-host-scan-failure", sshMgr, scanner);
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        Assert.Equal([("10.1.2.3", 22)], scanner.Attempts);
        Assert.Empty(launcher.Calls);
        Assert.Equal(
            [("SSH host key preflight failed: ssh-keyscan.exe timed out.", "Test", true)],
            messages);
        Assert.False(File.Exists(knownHostsPath));
    }

    [Fact]
    public void LaunchSshShell_WhenScannerThrowsAfterKnownHostAppears_LaunchesWithStrictKnownHosts()
    {
        using var sshMgr = new SshConnectionManager();
        var expectedIdentity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "10.1.2.3");
        var verifier = new SequencedKnownHostVerifier(false, true);
        var scanner = new CountingHostKeyScanner((_, _) =>
            throw new InvalidOperationException("ssh-keyscan.exe timed out."));
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new TestProcessStarter();
        var module = new LaunchModule(
            new VncService(sshMgr),
            new ProcessLauncherModule(messenger, launcher.Start),
            verifier,
            scanner);
        module.SshExePathProviderForTest = () => "ssh.exe";
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        Assert.Equal([expectedIdentity, expectedIdentity], verifier.KnownHostChecks);
        Assert.Equal(0, verifier.VerifyCalls);
        Assert.Equal([("10.1.2.3", 22)], scanner.Attempts);
        Assert.Empty(messages);
        var script = DecodePowerShellCommand(launcher.Calls.Single().Arguments);
        Assert.Contains("StrictHostKeyChecking=yes", script);
        Assert.Contains("UserKnownHostsFile=", script);
    }

    [Fact]
    public void LaunchSshShell_WhenUnknownScannedKeyIsRejected_ReportsFailureWithoutLaunching()
    {
        using var sshMgr = new SshConnectionManager();
        var scanner = new CountingHostKeyScanner((_, _) =>
        [
            new SshHostKeyPresented("ssh-ed25519", "KEY", "fingerprint", null),
        ]);
        var promptCalls = 0;
        var (module, launcher, knownHostsPath) = CreateSshPreflightModule(
            "unknown-host-rejected",
            sshMgr,
            scanner,
            _ =>
            {
                promptCalls++;
                return SshHostKeyPromptDecision.Reject;
            });
        var messages = new List<(string Message, string Title, bool IsError)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));

        module.LaunchSshShell("admin", "10.1.2.3", null, "Test");

        Assert.Equal([("10.1.2.3", 22)], scanner.Attempts);
        Assert.Equal(1, promptCalls);
        Assert.Empty(launcher.Calls);
        Assert.Equal([("SSH host key was not trusted.", "Test", true)], messages);
        Assert.False(File.Exists(knownHostsPath));
    }

    private (LaunchModule Module, TestProcessStarter Launcher, string KnownHostsPath)
        CreateSshPreflightModule(
            string name,
            SshConnectionManager sshManager,
            ISshHostKeyScanner scanner,
            Func<SshHostKeyPromptRequest, SshHostKeyPromptDecision>? prompt = null)
    {
        var dir = CreateTestDirectory(name);
        var knownHostsPath = Path.Combine(dir, "known_hosts");
        var verifier = new SshHostKeyVerifier(
            new SshKnownHostsStore(knownHostsPath, sshKeygenPath: null),
            prompt ?? (_ => SshHostKeyPromptDecision.Reject));
        var messenger = new MessagingModule(null, new TestMessageDisplay());
        var launcher = new TestProcessStarter();
        var module = new LaunchModule(
            new VncService(sshManager),
            new ProcessLauncherModule(messenger, launcher.Start),
            verifier,
            scanner);
        module.SshExePathProviderForTest = () => "ssh.exe";
        return (module, launcher, knownHostsPath);
    }

    private string CreateTestDirectory(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void AssertOpenFolder(TestProcessStarter launcher, string expectedPath)
    {
        var startInfo = Assert.Single(launcher.StartInfos);
        Assert.Equal("explorer.exe", startInfo.FileName);
        Assert.Empty(startInfo.Arguments);
        Assert.Collection(startInfo.ArgumentList, argument => Assert.Equal(expectedPath, argument));
        Assert.True(startInfo.UseShellExecute);
    }

    private static string AssertOpenFolderUnder(TestProcessStarter launcher, string expectedParent)
    {
        var startInfo = Assert.Single(launcher.StartInfos);
        Assert.Equal("explorer.exe", startInfo.FileName);
        Assert.True(startInfo.UseShellExecute);
        Assert.Empty(startInfo.Arguments);
        var openedPath = Assert.Single(startInfo.ArgumentList);
        Assert.StartsWith(
            Path.GetFullPath(expectedParent) + Path.DirectorySeparatorChar,
            Path.GetFullPath(openedPath),
            StringComparison.OrdinalIgnoreCase);
        return openedPath;
    }

    private static void AssertDateFolderMatchesExecutionWindow(
        string path,
        DateOnly before,
        DateOnly after)
    {
        var folderName = Path.GetFileName(path);
        Assert.Contains(folderName, new[]
        {
            before.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            after.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        });
    }

    private sealed class CountingHostKeyScanner : ISshHostKeyScanner
    {
        private readonly Func<string, int, IReadOnlyList<SshHostKeyPresented>> _scan;

        public CountingHostKeyScanner(
            Func<string, int, IReadOnlyList<SshHostKeyPresented>>? scan = null)
        {
            _scan = scan ?? ((_, _) => Array.Empty<SshHostKeyPresented>());
        }

        public List<(string Host, int Port)> Attempts { get; } = [];
        public int Calls => Attempts.Count;

        public IReadOnlyList<SshHostKeyPresented> Scan(string host, int port)
        {
            Attempts.Add((host, port));
            return _scan(host, port);
        }
    }

    private sealed class SequencedKnownHostVerifier : ISshHostKeyVerifier
    {
        private readonly Queue<bool> _knownHostResults;

        public SequencedKnownHostVerifier(params bool[] knownHostResults)
        {
            _knownHostResults = new Queue<bool>(knownHostResults);
        }

        public List<SshHostKeyIdentity> KnownHostChecks { get; } = [];
        public int VerifyCalls { get; private set; }

        public bool HasKnownHostEntry(SshHostKeyIdentity identity)
        {
            KnownHostChecks.Add(identity);
            return _knownHostResults.Dequeue();
        }

        public SshHostKeyVerifyResult Verify(
            SshHostKeyIdentity identity,
            SshHostKeyPresented presentedKey,
            bool allowPrompt)
        {
            VerifyCalls++;
            return new SshHostKeyVerifyResult(false, SshHostKeyPromptKind.Unknown);
        }

        public SshHostKeyVerifyResult VerifyAll(
            SshHostKeyIdentity identity,
            IReadOnlyList<SshHostKeyPresented> presentedKeys,
            bool allowPrompt)
        {
            VerifyCalls++;
            return new SshHostKeyVerifyResult(false, SshHostKeyPromptKind.Unknown);
        }
    }

    private static string DecodePowerShellCommand(string? arguments)
    {
        Assert.NotNull(arguments);
        const string marker = "-EncodedCommand ";
        var index = arguments.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Missing {marker} in {arguments}");
        var encoded = arguments[(index + marker.Length)..].Trim();
        return Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
    }
    [Fact]
    public void LaunchVnc_WithUsername_WritesTheUsernameLine()
    {
        var (module, launcher, _) = Create();

        var result = module.LaunchVnc(5901, "vnc-secret", "viewer");

        Assert.Equal(LaunchResult.Launched, result);
        var path = Assert.Single(launcher.Calls).FileName;
        var text = File.ReadAllLines(path);
        Assert.Contains("username=viewer", text);
        Assert.Contains(text, line => line.StartsWith("password=", StringComparison.Ordinal));
    }

    [Fact]
    public void LaunchVnc_WithoutUsername_OmitsTheUsernameLine()
    {
        var (module, launcher, _) = Create();

        var result = module.LaunchVnc(5901, "vnc-secret");

        Assert.Equal(LaunchResult.Launched, result);
        var path = Assert.Single(launcher.Calls).FileName;
        var text = File.ReadAllLines(path);
        Assert.DoesNotContain(text, line => line.StartsWith("username=", StringComparison.Ordinal));
    }

    [Fact]
    public void LaunchVnc_BlankPassword_NamesTheGivenPageInTheMessage()
    {
        var (module, launcher, _) = Create();
        string? capturedMsg = null;
        module.MessageRequested += (msg, _, _) => capturedMsg = msg;

        var result = module.LaunchVnc(5901, null, null, "Copy-Stations");

        Assert.Equal(LaunchResult.Failed, result);
        Assert.Empty(launcher.Calls);
        Assert.Contains("Copy-Stations", capturedMsg ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void LaunchVnc_BlankPassword_DefaultsToTheCredentialsPage()
    {
        var (module, _, _) = Create();
        string? capturedMsg = null;
        module.MessageRequested += (msg, _, _) => capturedMsg = msg;

        module.LaunchVnc(5901, string.Empty);

        Assert.Contains("Credentials", capturedMsg ?? string.Empty, StringComparison.Ordinal);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Ipc;
using TheConnectorApp.Services;
using TheConnectorApp.Tests.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

public class FtpModuleTests
{
    [Fact]
    public void PrepareFtpLocalPath_WithNullBase_ReturnsNull()
    {
        // Both flags false → early-return path returns basePath as-is (null at runtime).
        var result = FtpLauncher.PrepareFtpLocalPathForTail(null!, "N123AB", false, false, out var error);
        Assert.Null(result);
        Assert.Null(error);
    }

    [Fact]
    public async Task LaunchMainFtpAsync_WithoutIpcHost_ReportsFailureAndCompletesOnce()
    {
        var module = new FtpModule();
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchMainFtpAsync(
            targetIp: "192.0.2.10",
            user: "test-user",
            password: "test-password",
            ftpLocalPath: null,
            ensureTailFolder: false,
            createDailyFolders: false,
            tail: "N123AB");

        Assert.Collection(
            messages,
            message =>
            {
                Assert.Equal(
                    "Set a Default Log path in FTP Setup to reuse a local folder. Launching with the user profile this time.",
                    message.Message);
                Assert.Equal("FTP Local Folder Not Set", message.Title);
                Assert.False(message.IsError);
            },
            message =>
            {
                Assert.Equal("Internal error: IPC host not registered.", message.Message);
                Assert.Equal("FTP Launch Failed", message.Title);
                Assert.True(message.IsError);
            });
        Assert.Collection(
            completions,
            completion =>
            {
                Assert.False(completion.Success);
                Assert.Equal("IPC host not registered", completion.Error);
            });
    }

    [Fact(Timeout = 10_000)]
    public async Task LaunchMainFtpAsync_ConfiguredHost_UsesExactMainSessionAndCompletesOnce()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-module-");
        try
        {
            await using var host = new IpcFtpHost();
            host.SessionConfiguratorForTest = session =>
            {
                session.PipeHostFactory = (_, _, _) => new FakePipeHost();
                session.SpawnFzConnectorOverride = _ => { };
            };
            LaunchSnapshot? capturedSnapshot = null;
            host.ClientFactoryForTest = snapshot =>
            {
                capturedSnapshot = snapshot;
                return new InstantConnectClient();
            };

            var module = new FtpModule();
            module.RegisterIpcHostProvider(() => host);
            module.RegisterDeviceNameProvider(() => "N999ZZ");
            var messages = new List<(string Message, string Title, bool IsError)>();
            var completions = new List<(bool Success, string? Error)>();
            module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));
            module.LaunchCompleted += (success, error) => completions.Add((success, error));

            await module.LaunchMainFtpAsync(
                targetIp: "192.0.2.25",
                user: "main-user",
                password: "main-password",
                ftpLocalPath: tempRoot.FullName,
                ensureTailFolder: false,
                createDailyFolders: false,
                tail: "fallback-tail");

            Assert.Empty(messages);
            Assert.Collection(
                completions,
                completion =>
                {
                    Assert.True(completion.Success);
                    Assert.Null(completion.Error);
                });
            Assert.Equal(
                new LaunchSnapshot(
                    TransferProtocol.Sftp,
                    "main",
                    "192.0.2.25",
                    22,
                    "main-user",
                    "main-password",
                    "N999ZZ",
                    tempRoot.FullName,
                    "/",
                    new SshHostKeyIdentity(
                        "192.0.2.25",
                        22,
                        "192.0.2.25",
                        "N999ZZ")),
                capturedSnapshot);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_WithoutSsh_RequestsConnectionAndCompletesOnce()
    {
        var module = new FtpModule();
        module.RegisterPortsSource(() => new TunnelPorts(
            VncPort: 5900,
            SfcsHost: "127.0.0.1",
            SfcsPort: 80,
            Http8080Port: 8080,
            CcsSftpPort: 22,
            CcsFtpPort: 21));
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) => messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchCcsFtpAsync("ccs-user", "ccs-password", ccsFtpLocalPath: null);

        Assert.Collection(
            messages,
            message =>
            {
                Assert.Equal(
                    "Start a connection first (Ping -> Connect) before opening CCS-FTP.",
                    message.Message);
                Assert.Equal("Connection Required", message.Title);
                Assert.False(message.IsError);
            });
        Assert.Collection(
            completions,
            completion =>
            {
                Assert.False(completion.Success);
                Assert.Equal("SSH not connected.", completion.Error);
            });
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_SftpAvailable_TrustsAndLaunchesExactSession()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-ccs-sftp-");
        using var sessionCts = new CancellationTokenSource();
        try
        {
            var ssh = new FakeFtpSshContext
            {
                IsConnected = true,
                TabSlug = "tab-a",
                SessionToken = sessionCts.Token,
                ProbeSftpResult = true,
            };
            var host = new FakeFtpIpcHost();
            var module = CreateConfiguredCcsModule(ssh, host);
            var completions = new List<(bool Success, string? Error)>();
            var messages = new List<(string Message, string Title, bool IsError)>();
            module.LaunchCompleted += (success, error) => completions.Add((success, error));
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));

            await module.LaunchCcsFtpAsync(
                "ccs-user", "ccs-password", tempRoot.FullName);

            Assert.Equal([(2022u, 3000)], ssh.SftpProbes);
            Assert.Empty(ssh.FtpProbes);
            Assert.Equal([true], ssh.SftpAvailabilityWrites);
            var trust = Assert.Single(ssh.TrustCalls);
            Assert.Equal("ccs-user", trust.User);
            Assert.Equal("ccs-password", trust.Password);
            Assert.Equal(2022u, trust.Port);
            Assert.Equal("ccs-ftp", trust.Source);
            Assert.Equal(
                new SshHostKeyIdentity(
                    "127.0.0.1",
                    2022,
                    "theconnector-ccs-tab-a",
                    "N555AA CCS"),
                trust.Identity);

            var launch = Assert.Single(host.CcsCalls);
            Assert.True(launch.SftpAvailable);
            Assert.Equal(2022u, launch.SftpPort);
            Assert.Equal(2121u, launch.FtpPort);
            Assert.Equal("ccs-user", launch.CcsUser);
            Assert.Equal("ccs-password", launch.CcsPass);
            Assert.Null(launch.FtpSession);
            Assert.Equal("N555AA", launch.DeviceName);
            Assert.Equal(tempRoot.FullName, launch.LocalDir);
            Assert.Equal(trust.Identity, launch.Identity);
            Assert.Equal(sessionCts.Token, launch.Token);
            Assert.Empty(messages);
            Assert.Equal((true, (string?)null), Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchCcsFtpAsync_SftpUnavailable_UsesProbedOrCachedFtpAlgSession(
        bool ftpCached)
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-ccs-alg-");
        try
        {
            var ssh = new FakeFtpSshContext
            {
                IsConnected = true,
                ProbeSftpResult = false,
                ProbeFtpResult = true,
                CcsFtpAvailable = ftpCached,
            };
            var host = new FakeFtpIpcHost();
            var module = CreateConfiguredCcsModule(ssh, host);
            var providerCalls = new List<(string User, string Pass)>();
            var completions = new List<(bool Success, string? Error)>();
            var messages = new List<(string Message, string Title, bool IsError)>();
            module.LaunchCompleted += (success, error) => completions.Add((success, error));
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));
            module.RegisterSessionProvider((user, pass) =>
            {
                providerCalls.Add((user, pass));
                return ("alg-user", "alg-token");
            });

            await module.LaunchCcsFtpAsync(
                "real-ccs-user", "real-ccs-password", tempRoot.FullName);

            Assert.Equal([(2022u, 3000)], ssh.SftpProbes);
            if (ftpCached)
                Assert.Empty(ssh.FtpProbes);
            else
                Assert.Equal([(2121u, 3000)], ssh.FtpProbes);
            Assert.Equal([false], ssh.SftpAvailabilityWrites);
            Assert.Equal([true], ssh.FtpAvailabilityWrites);
            Assert.Equal([("real-ccs-user", "real-ccs-password")], providerCalls);
            Assert.Empty(ssh.TrustCalls);
            var launch = Assert.Single(host.CcsCalls);
            Assert.False(launch.SftpAvailable);
            Assert.Equal(("alg-user", "alg-token"), launch.FtpSession);
            Assert.Null(launch.Identity);
            Assert.Empty(messages);
            Assert.Equal((true, (string?)null), Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_NeitherProtocolReachable_ReportsExactFailure()
    {
        var ssh = new FakeFtpSshContext
        {
            IsConnected = true,
            ProbeSftpResult = false,
            ProbeFtpResult = false,
        };
        var host = new FakeFtpIpcHost();
        var module = CreateConfiguredCcsModule(ssh, host, registerSessionProvider: false);
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchCcsFtpAsync("ccs-user", "ccs-pass", null);

        Assert.Empty(host.CcsCalls);
        Assert.Equal(
            ("CCS FTP/SFTP is not reachable through the tunnel right now.",
                "CCS Unreachable", true),
            Assert.Single(messages));
        Assert.Equal(
            (false, "CCS FTP/SFTP not reachable."),
            Assert.Single(completions));
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_UntrustedSftpHost_StopsBeforeLaunch()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-ccs-trust-");
        try
        {
            var ssh = new FakeFtpSshContext
            {
                IsConnected = true,
                CcsSftpAvailable = true,
                TrustResult = (false, "Host key rejected."),
            };
            var host = new FakeFtpIpcHost();
            var module = CreateConfiguredCcsModule(ssh, host);
            var messages = new List<(string Message, string Title, bool IsError)>();
            var completions = new List<(bool Success, string? Error)>();
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));
            module.LaunchCompleted += (success, error) => completions.Add((success, error));

            await module.LaunchCcsFtpAsync("ccs-user", "ccs-pass", tempRoot.FullName);

            Assert.Empty(ssh.SftpProbes);
            Assert.Empty(host.CcsCalls);
            Assert.Equal(
                ("Host key rejected.", "CCS-FTP Launch Failed", true),
                Assert.Single(messages));
            Assert.Equal((false, "Host key rejected."), Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_FtpReachableWithoutSession_ReportsExactFailure()
    {
        var ssh = new FakeFtpSshContext
        {
            IsConnected = true,
            ProbeSftpResult = false,
            ProbeFtpResult = true,
        };
        var host = new FakeFtpIpcHost();
        var module = CreateConfiguredCcsModule(ssh, host, registerSessionProvider: false);
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchCcsFtpAsync("ccs-user", "ccs-pass", null);

        Assert.Empty(host.CcsCalls);
        Assert.Equal(
            ("FTP endpoint not ready — try again in a moment.",
                "FTP Session Error", true),
            Assert.Single(messages));
        Assert.Equal((false, "FTP endpoint not ready."), Assert.Single(completions));
    }

    [Fact]
    public async Task LaunchMainFtpAsync_HostFailure_ForwardsExactRequestAndError()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-main-fail-");
        try
        {
            var host = new FakeFtpIpcHost
            {
                MainResult = (false, "synthetic host failure"),
            };
            var module = new FtpModule();
            module.RegisterIpcHostProvider(() => host);
            module.RegisterDeviceNameProvider(() => "N777BB");
            var messages = new List<(string Message, string Title, bool IsError)>();
            var completions = new List<(bool Success, string? Error)>();
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));
            module.LaunchCompleted += (success, error) => completions.Add((success, error));

            await module.LaunchMainFtpAsync(
                "192.0.2.77", "main-user", "main-pass",
                tempRoot.FullName, false, false, "fallback-tail");

            var launch = Assert.Single(host.MainCalls);
            Assert.Equal("192.0.2.77", launch.TargetIp);
            Assert.Equal("main-user", launch.User);
            Assert.Equal("main-pass", launch.Password);
            Assert.Equal("N777BB", launch.DeviceName);
            Assert.Equal(tempRoot.FullName, launch.LocalDir);
            Assert.Equal(
                new SshHostKeyIdentity(
                    "192.0.2.77",
                    22,
                    "192.0.2.77",
                    "N777BB"),
                launch.Identity);
            Assert.Equal(
                ("synthetic host failure", "FTP Launch Failed", true),
                Assert.Single(messages));
            Assert.Equal(
                (false, "synthetic host failure"),
                Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchMainFtpAsync_HostThrows_ReportsExceptionAndCompletesOnce()
    {
        var host = new FakeFtpIpcHost
        {
            MainException = new InvalidOperationException("synthetic main launch crash"),
        };
        var module = new FtpModule();
        module.RegisterIpcHostProvider(() => host);
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchMainFtpAsync(
            "192.0.2.88", "main-user", "main-pass",
            AppContext.BaseDirectory, false, false, "N888CC");

        Assert.Single(host.MainCalls);
        Assert.Equal(
            ("synthetic main launch crash", "FTP Launch Failed", true),
            Assert.Single(messages));
        Assert.Equal(
            (false, "synthetic main launch crash"),
            Assert.Single(completions));
    }

    [Fact]
    public async Task LaunchMainFtpAsync_AutomationWithoutConfiguredPath_WarnsAndUsesUserProfile()
    {
        var host = new FakeFtpIpcHost();
        var module = new FtpModule();
        module.RegisterIpcHostProvider(() => host);
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchMainFtpAsync(
            "192.0.2.89", "main-user", "main-pass",
            ftpLocalPath: null,
            ensureTailFolder: true,
            createDailyFolders: false,
            tail: "N889DD");

        Assert.Equal(
            ("Set a Default Log path in FTP Setup to auto-create tail/day folders. " +
                "Launching with the user profile this time.",
                "FTP Local Folder Not Set", false),
            Assert.Single(messages));
        Assert.Equal(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Assert.Single(host.MainCalls).LocalDir);
        Assert.Equal((true, (string?)null), Assert.Single(completions));
    }

    [Fact]
    public async Task LaunchMainFtpAsync_ConfiguredPathMissing_WarnsAndUsesUserProfile()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-main-missing-");
        try
        {
            var missingPath = Path.Combine(tempRoot.FullName, "configured-folder");
            Assert.False(Directory.Exists(missingPath));
            var host = new FakeFtpIpcHost();
            var module = new FtpModule();
            module.RegisterIpcHostProvider(() => host);
            var messages = new List<(string Message, string Title, bool IsError)>();
            var completions = new List<(bool Success, string? Error)>();
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));
            module.LaunchCompleted += (success, error) => completions.Add((success, error));

            await module.LaunchMainFtpAsync(
                "192.0.2.91", "main-user", "main-pass",
                missingPath,
                ensureTailFolder: false,
                createDailyFolders: false,
                tail: "N891FF");

            Assert.Equal(
                ($"Configured FTP local folder was not found:\n{missingPath}",
                    "FTP Local Folder Missing", false),
                Assert.Single(messages));
            Assert.Equal(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Assert.Single(host.MainCalls).LocalDir);
            Assert.Equal((true, (string?)null), Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_ConfiguredPathMissing_WarnsAndUsesUserProfile()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-ccs-missing-");
        try
        {
            var missingPath = Path.Combine(tempRoot.FullName, "configured-folder");
            Assert.False(Directory.Exists(missingPath));
            var ssh = new FakeFtpSshContext
            {
                IsConnected = true,
                CcsSftpAvailable = true,
                TabSlug = "tab-missing-path",
            };
            var host = new FakeFtpIpcHost();
            var module = CreateConfiguredCcsModule(ssh, host);
            var messages = new List<(string Message, string Title, bool IsError)>();
            var completions = new List<(bool Success, string? Error)>();
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));
            module.LaunchCompleted += (success, error) => completions.Add((success, error));

            await module.LaunchCcsFtpAsync("ccs-user", "ccs-pass", missingPath);

            Assert.Equal(
                ($"Configured CCS FTP local folder was not found:\n{missingPath}",
                    "FTP Local Folder Missing", false),
                Assert.Single(messages));
            Assert.Equal(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Assert.Single(host.CcsCalls).LocalDir);
            Assert.Equal((true, (string?)null), Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchMainFtpAsync_TailFolderCreationFails_StopsBeforeHost()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ftp-module-path-fail-");
        try
        {
            const string tail = "N890EE";
            File.WriteAllText(Path.Combine(tempRoot.FullName, tail), "occupied");
            var host = new FakeFtpIpcHost();
            var module = new FtpModule();
            module.RegisterIpcHostProvider(() => host);
            var messages = new List<(string Message, string Title, bool IsError)>();
            var completions = new List<(bool Success, string? Error)>();
            module.MessageRequested += (message, title, isError) =>
                messages.Add((message, title, isError));
            module.LaunchCompleted += (success, error) => completions.Add((success, error));

            await module.LaunchMainFtpAsync(
                "192.0.2.90", "main-user", "main-pass",
                tempRoot.FullName,
                ensureTailFolder: true,
                createDailyFolders: false,
                tail);

            Assert.Empty(host.MainCalls);
            var message = Assert.Single(messages);
            Assert.StartsWith("Could not prepare the FTP local folder:\n", message.Message);
            Assert.Equal("FTP Local Folder Error", message.Title);
            Assert.True(message.IsError);
            Assert.Equal(
                (false, "Path automation enabled but local folder preparation failed."),
                Assert.Single(completions));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchCcsFtpAsync_WithoutIpcHost_ReportsFailureAndCompletesOnce()
    {
        var ssh = new FakeFtpSshContext
        {
            IsConnected = true,
            CcsSftpAvailable = true,
        };
        var module = new FtpModule();
        module.RegisterSshModule(ssh);
        module.RegisterPortsSource(() => new TunnelPorts(
            VncPort: 5900,
            SfcsHost: "127.0.0.1",
            SfcsPort: 80,
            Http8080Port: 8080,
            CcsSftpPort: 2022,
            CcsFtpPort: 2121));
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchCcsFtpAsync(
            "ccs-user", "ccs-pass", AppContext.BaseDirectory);

        Assert.Empty(ssh.TrustCalls);
        Assert.Equal(
            ("Internal error: IPC host not registered.", "CCS-FTP Launch Failed", true),
            Assert.Single(messages));
        Assert.Equal(
            (false, "IPC host not registered"),
            Assert.Single(completions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchCcsFtpAsync_HostFailureOrException_ReportsAndCompletesOnce(
        bool throws)
    {
        var ssh = new FakeFtpSshContext
        {
            IsConnected = true,
            CcsSftpAvailable = true,
        };
        var host = new FakeFtpIpcHost();
        if (throws)
            host.CcsException = new InvalidOperationException("synthetic CCS launch crash");
        else
            host.CcsResult = (false, "synthetic CCS launch failure");
        var module = CreateConfiguredCcsModule(ssh, host);
        var messages = new List<(string Message, string Title, bool IsError)>();
        var completions = new List<(bool Success, string? Error)>();
        module.MessageRequested += (message, title, isError) =>
            messages.Add((message, title, isError));
        module.LaunchCompleted += (success, error) => completions.Add((success, error));

        await module.LaunchCcsFtpAsync(
            "ccs-user", "ccs-pass", AppContext.BaseDirectory);

        Assert.Single(ssh.TrustCalls);
        Assert.Single(host.CcsCalls);
        var expected = throws
            ? "synthetic CCS launch crash"
            : "synthetic CCS launch failure";
        Assert.Equal(
            (expected, "CCS-FTP Launch Failed", true),
            Assert.Single(messages));
        Assert.Equal((false, expected), Assert.Single(completions));
    }

    private static FtpModule CreateConfiguredCcsModule(
        FakeFtpSshContext ssh,
        FakeFtpIpcHost host,
        bool registerSessionProvider = true)
    {
        var module = new FtpModule();
        module.RegisterSshModule(ssh);
        module.RegisterPortsSource(() => new TunnelPorts(
            VncPort: 5900,
            SfcsHost: "127.0.0.1",
            SfcsPort: 80,
            Http8080Port: 8080,
            CcsSftpPort: 2022,
            CcsFtpPort: 2121));
        module.RegisterIpcHostProvider(() => host);
        module.RegisterDeviceNameProvider(() => "N555AA");
        if (registerSessionProvider)
        {
            module.RegisterSessionProvider((_, _) => ("alg-user", "alg-token"));
        }
        return module;
    }

    private sealed class FakeFtpSshContext : IFtpSshContext
    {
        public bool IsConnected { get; set; }
        public bool CcsSftpAvailable { get; set; }
        public bool CcsFtpAvailable { get; set; }
        public CancellationToken SessionToken { get; set; }
        public string? TabSlug { get; set; }
        public bool ProbeSftpResult { get; set; }
        public bool ProbeFtpResult { get; set; }
        public (bool Success, string Error) TrustResult { get; set; } = (true, "");
        public List<(uint Port, int TimeoutMs)> SftpProbes { get; } = new();
        public List<(uint Port, int TimeoutMs)> FtpProbes { get; } = new();
        public List<bool> SftpAvailabilityWrites { get; } = new();
        public List<bool> FtpAvailabilityWrites { get; } = new();
        public List<TrustCall> TrustCalls { get; } = new();

        public Task<bool> ProbeCcsSftpAsync(uint port, int timeoutMs)
        {
            SftpProbes.Add((port, timeoutMs));
            return Task.FromResult(ProbeSftpResult);
        }

        public Task<bool> ProbeCcsFtpAsync(uint port, int timeoutMs)
        {
            FtpProbes.Add((port, timeoutMs));
            return Task.FromResult(ProbeFtpResult);
        }

        public void SetCcsSftpAvailable(bool value)
        {
            CcsSftpAvailable = value;
            SftpAvailabilityWrites.Add(value);
        }

        public void SetCcsFtpAvailable(bool value)
        {
            CcsFtpAvailable = value;
            FtpAvailabilityWrites.Add(value);
        }

        public Task<(bool Success, string Error)> EnsureCcsHostKeyTrustedAsync(
            string ccsUser,
            string ccsPass,
            uint ccsSftpPort,
            SshHostKeyIdentity identity,
            string source,
            TimeSpan? timeout = null)
        {
            TrustCalls.Add(new TrustCall(
                ccsUser, ccsPass, ccsSftpPort, identity, source, timeout));
            return Task.FromResult(TrustResult);
        }
    }

    private sealed record TrustCall(
        string User,
        string Password,
        uint Port,
        SshHostKeyIdentity Identity,
        string Source,
        TimeSpan? Timeout);

    private sealed class FakeFtpIpcHost : IFtpIpcHost
    {
        public List<CcsLaunchCall> CcsCalls { get; } = new();
        public List<MainLaunchCall> MainCalls { get; } = new();
        public (bool Success, string? Error) MainResult { get; set; } = (true, null);
        public (bool Success, string? Error) CcsResult { get; set; } = (true, null);
        public Exception? MainException { get; set; }
        public Exception? CcsException { get; set; }

        public Task<(bool Success, string? Error)> LaunchMainAsync(
            string targetIp,
            string user,
            string password,
            string deviceName,
            string localDir,
            SshHostKeyIdentity? hostKeyIdentity = null,
            CancellationToken ct = default)
        {
            MainCalls.Add(new MainLaunchCall(
                targetIp, user, password, deviceName, localDir, hostKeyIdentity, ct));
            if (MainException is not null)
                throw MainException;
            return Task.FromResult(MainResult);
        }

        public Task<(bool Success, string? Error)> LaunchCcsAsync(
            bool sftpAvailable,
            uint loopbackSftpPort,
            uint loopbackFtpPort,
            string ccsUser,
            string ccsPass,
            (string SessionUser, string SessionPass)? ftpSession,
            string deviceName,
            string localDir,
            SshHostKeyIdentity? ccsSftpHostKeyIdentity = null,
            CancellationToken ct = default)
        {
            CcsCalls.Add(new CcsLaunchCall(
                sftpAvailable,
                loopbackSftpPort,
                loopbackFtpPort,
                ccsUser,
                ccsPass,
                ftpSession,
                deviceName,
                localDir,
                ccsSftpHostKeyIdentity,
                ct));
            if (CcsException is not null)
                throw CcsException;
            return Task.FromResult(CcsResult);
        }
    }

    private sealed record MainLaunchCall(
        string TargetIp,
        string User,
        string Password,
        string DeviceName,
        string LocalDir,
        SshHostKeyIdentity? Identity,
        CancellationToken Token);

    private sealed record CcsLaunchCall(
        bool SftpAvailable,
        uint SftpPort,
        uint FtpPort,
        string CcsUser,
        string CcsPass,
        (string SessionUser, string SessionPass)? FtpSession,
        string DeviceName,
        string LocalDir,
        SshHostKeyIdentity? Identity,
        CancellationToken Token);
}

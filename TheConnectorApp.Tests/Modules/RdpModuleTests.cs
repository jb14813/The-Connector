using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TheConnectorApp;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules;

public class RdpModuleTests : IDisposable
{
    private readonly string _tempRoot =
        Directory.CreateTempSubdirectory("tc-rdp-module-").FullName;

    public void Dispose()
    {
        Directory.Delete(_tempRoot, recursive: true);
    }

    private (RdpModule module, TestProcessStarter processLauncher, TestRdpCredentials credentials) CreateModule(
        Action<System.Diagnostics.ProcessStartInfo>? onProcessStart = null,
        Action<string, string, string>? writeTermsrvCredential = null,
        Action<string>? deleteTermsrvCredential = null)
    {
        var messenger = new MessagingModule(SynchronizationContext.Current, new TestMessageDisplay());
        var processLauncher = new TestProcessStarter();
        var credentials = new TestRdpCredentials();
        var module = new RdpModule(
            new RdpLauncher(_tempRoot),
            new ProcessLauncherModule(messenger, startInfo =>
            {
                onProcessStart?.Invoke(startInfo);
                return processLauncher.Start(startInfo);
            }),
            writeTermsrvCredential ?? credentials.Write,
            deleteTermsrvCredential ?? credentials.Delete);
        return (module, processLauncher, credentials);
    }

    private static LaunchResult LaunchDefault(RdpModule module) =>
        module.Launch("127.0.0.1", "user", "pass", 1920, 1080,
            smartSizing: true, clipboardEnabled: true, autoReconnect: false,
            mapAllDrives: false, extraFolders: []);

    [Fact]
    public void Launch_CompletionObservesNotConnecting()
    {
        RdpModule? observedModule = null;
        bool? connectingAtProcessStart = null;
        bool? connectingAtCompletion = null;
        var (module, _, _) = CreateModule(_ =>
            connectingAtProcessStart = observedModule!.IsConnecting);
        observedModule = module;
        module.LaunchCompleted += (_, _) =>
            connectingAtCompletion = module.IsConnecting;
        Assert.False(module.IsConnecting);

        var result = LaunchDefault(module);

        Assert.Equal(LaunchResult.Launched, result);
        Assert.True(connectingAtProcessStart);
        Assert.False(connectingAtCompletion);
        Assert.False(module.IsConnecting);
    }

    [Fact]
    public void Launch_SuccessStartsProcessWithPreparedFileAndCredentials()
    {
        var (module, launcher, credentials) = CreateModule();

        var result = LaunchDefault(module);

        Assert.Equal(LaunchResult.Launched, result);
        Assert.Single(launcher.Calls);
        var rdpPath = Assert.Single(launcher.StartInfos).Arguments.Trim('"');
        Assert.StartsWith(
            Path.Combine(_tempRoot, "rdp") + Path.DirectorySeparatorChar,
            rdpPath);
        Assert.Equal([("127.0.0.1", "user", "pass")], credentials.Writes);
    }

    [Fact]
    public void Launch_ProcessStartFails_RemovesPreparedFileAndCredential()
    {
        string? attemptedRdpPath = null;
        var (module, _, credentials) = CreateModule(startInfo =>
        {
            attemptedRdpPath = startInfo.Arguments.Trim('"');
            throw new InvalidOperationException("mstsc start failed");
        });

        var result = LaunchDefault(module);

        Assert.Equal(LaunchResult.Failed, result);
        Assert.NotNull(attemptedRdpPath);
        Assert.False(File.Exists(attemptedRdpPath));
        Assert.Equal([("127.0.0.1", "user", "pass")], credentials.Writes);
        Assert.Equal(["127.0.0.1"], credentials.Deletes);
    }

    [Fact]
    public void Launch_CredentialWriteFails_ReturnsFailedWithoutStartingProcess()
    {
        var (module, launcher, credentials) = CreateModule(
            writeTermsrvCredential: (_, _, _) =>
                throw new InvalidOperationException("credential write failed"));
        var completions = new List<(string? Error, string? Warning)>();
        bool? connectingAtCompletion = null;
        module.LaunchCompleted += (error, warning) =>
        {
            connectingAtCompletion = module.IsConnecting;
            completions.Add((error, warning));
        };

        var result = LaunchDefault(module);

        Assert.Equal(LaunchResult.Failed, result);
        Assert.False(module.IsConnecting);
        Assert.False(connectingAtCompletion);
        Assert.Empty(launcher.Calls);
        Assert.Empty(credentials.Writes);
        Assert.Empty(credentials.Deletes);
        Assert.Equal(
            [("Could not store RDP credential: credential write failed", null)],
            completions);
    }

    [Fact]
    public void Launch_CredentialCleanupFails_StillRemovesPreparedFileAndReportsLaunchFailure()
    {
        string? attemptedRdpPath = null;
        var deleteCalls = 0;
        var (module, _, credentials) = CreateModule(
            onProcessStart: startInfo =>
            {
                attemptedRdpPath = startInfo.Arguments.Trim('"');
                throw new InvalidOperationException("mstsc start failed");
            },
            deleteTermsrvCredential: _ =>
            {
                deleteCalls++;
                throw new InvalidOperationException("credential delete failed");
            });
        var completions = new List<(string? Error, string? Warning)>();
        module.LaunchCompleted += (error, warning) => completions.Add((error, warning));

        var result = LaunchDefault(module);

        Assert.Equal(LaunchResult.Failed, result);
        Assert.False(module.IsConnecting);
        Assert.NotNull(attemptedRdpPath);
        Assert.False(File.Exists(attemptedRdpPath));
        Assert.Equal(1, deleteCalls);
        Assert.Equal([("127.0.0.1", "user", "pass")], credentials.Writes);
        Assert.Empty(credentials.Deletes);
        Assert.Equal([("Process failed to start", null)], completions);
    }

    [Fact]
    public void Launch_SecondLaunch_RelaunchesWithoutStateGate()
    {
        var (module, launcher, _) = CreateModule();
        LaunchDefault(module);
        Assert.Single(launcher.Calls);

        var result = LaunchDefault(module);

        Assert.Equal(LaunchResult.Launched, result);
        Assert.Equal(2, launcher.Calls.Count);
    }

    [Fact]
    public void CleanupTermsrvCredentials_DeletesEachWrittenHostOnce()
    {
        var (module, _, credentials) = CreateModule();
        LaunchDefault(module);
        LaunchDefault(module);

        module.CleanupTermsrvCredentials();

        Assert.Equal(["127.0.0.1"], credentials.Deletes);
    }

    private sealed class TestRdpCredentials
    {
        public List<(string Host, string Username, string Password)> Writes { get; } = [];
        public List<string> Deletes { get; } = [];

        public void Write(string host, string username, string password) =>
            Writes.Add((host, username, password));

        public void Delete(string host) => Deletes.Add(host);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class ConnectionContextRdpStateTests : IDisposable
{
    private readonly string _tempRoot =
        Directory.CreateTempSubdirectory("tc-connection-rdp-").FullName;
    private readonly TestProcessStarter _processStarter = new();
    private readonly List<(string Username, string Password)> _persistedCredentials = [];
    private readonly List<(string Host, string Username, string Password)> _termsrvWrites = [];
    private readonly List<string> _termsrvDeletes = [];
    private readonly List<(char Drive, string Path)> _mappedDrives = [];
    private readonly List<string> _unmappedDrives = [];

    public void Dispose()
    {
        Directory.Delete(_tempRoot, recursive: true);
    }

    private ConnectionContext CreateContext(IPingProbe? pingProbe = null)
    {
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var processLauncher = new ProcessLauncherModule(messaging, _processStarter.Start);
        var rdpLauncher = new RdpLauncher(
            _tempRoot,
            getExistingDrives: () => [],
            tryMapDrive: (drive, path) =>
            {
                _mappedDrives.Add((drive, path));
                return true;
            },
            tryUnmapDrive: drive =>
            {
                _unmappedDrives.Add(drive);
                return true;
            });
        var rdpModule = new RdpModule(
            rdpLauncher,
            processLauncher,
            writeTermsrvCredential: (host, user, password) =>
                _termsrvWrites.Add((host, user, password)),
            deleteTermsrvCredential: _termsrvDeletes.Add);
        return new ConnectionContext(
            null,
            processLauncher,
            new PortManager(),
            rdpModule,
            persistRdpCredentials: (user, password) =>
                _persistedCredentials.Add((user, password)),
            pingProbe: pingProbe ?? new ImmediateOfflinePingProbe());
    }

    private static void LaunchDefault(
        ConnectionContext ctx,
        IReadOnlyList<string>? extraFolders = null) =>
        ctx.LaunchRdp(
            "test-user",
            "test-pass",
            width: 1024,
            height: 768,
            smartSizing: true,
            clipboardEnabled: true,
            autoReconnect: true,
            mapAllDrives: false,
            extraFolders: extraFolders ?? []);

    [Fact]
    public void LaunchRdp_Twice_RemainsReadyUnlockedAndNeverRequestsConfirmation()
    {
        using var ctx = CreateContext(new ImmediateReadyPingProbe());
        ctx.SelectTail("RDP-TAIL", "127.0.0.1", isWindowsTail: true);
        ctx.StartPing();
        Assert.Equal(ConnectionPhase.Ready, ctx.Phase);

        var prompts = 0;
        ctx.ConfirmRequested += (_, _, _, _) => prompts++;

        LaunchDefault(ctx);
        LaunchDefault(ctx);

        Assert.Equal(ConnectionPhase.Ready, ctx.Phase);
        Assert.Equal("RDP Launched", ctx.StatusText);
        Assert.False(ctx.IsSelectionLocked);
        Assert.Equal(2, _processStarter.Calls.Count);
        Assert.Equal(0, prompts);
        Assert.Equal(
            ActionButtonMode.Connect,
            SessionButtonState.Compute(ctx.CurrentState, ctx.IsPinging).ActionMode);
        Assert.Equal(
            [
                ("127.0.0.1", "test-user", "test-pass"),
                ("127.0.0.1", "test-user", "test-pass"),
            ],
            _termsrvWrites);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommandBoundary_DoesNotCleanupRdpResources_ButDisposeDoes(bool disconnect)
    {
        var folder = Directory.CreateDirectory(
            Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"))).FullName;
        var ctx = CreateContext();
        try
        {
            ctx.SelectTail("RDP-TAIL", "127.0.0.1", isWindowsTail: true);
            LaunchDefault(ctx, [folder]);
            Assert.Equal([('Z', folder)], _mappedDrives);

            if (disconnect)
            {
                ctx.RequestDisconnect();
            }
            else
            {
                ctx.StartPing();
                ctx.StopPing();
            }

            Assert.Empty(_unmappedDrives);
            Assert.Empty(_termsrvDeletes);
        }
        finally
        {
            ctx.Dispose();
        }

        Assert.Equal(["Z"], _unmappedDrives);
        Assert.Equal(["127.0.0.1"], _termsrvDeletes);
    }

    [Fact]
    public void SelectTail_AfterRdpLaunch_CleansPreviousTailResources()
    {
        var folder = Directory.CreateDirectory(
            Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"))).FullName;
        using var ctx = CreateContext();
        ctx.SelectTail("RDP-TAIL", "127.0.0.1", isWindowsTail: true);
        LaunchDefault(ctx, [folder]);

        ctx.SelectTail("NEXT-TAIL", "127.0.0.2", isWindowsTail: true);

        Assert.Equal(["Z"], _unmappedDrives);
        Assert.Equal(["127.0.0.1"], _termsrvDeletes);
        Assert.Equal("NEXT-TAIL", ctx.Tail);
        Assert.Equal("127.0.0.2", ctx.TargetIp);
    }

    private sealed class ImmediateReadyPingProbe : IPingProbe
    {
        public Task<PingProbeReply?> SendPingAsync(
            string ip,
            int timeoutMs,
            TimeSpan? hardTimeout = null) =>
            Task.FromResult<PingProbeReply?>(
                new PingProbeReply(IPStatus.Success, 11));

        public Task<bool> CheckPingAsync(string ip) => Task.FromResult(true);
        public Task<bool> CheckSshPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> CheckRdpPortAsync(
            string ip,
            CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
    [Fact]
    public void LaunchRdp_PersistCredentialsFalse_NeverPersistsTheAircraftCredential()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("St. George, UT-Copy station", "10.32.4.18", isWindowsTail: true);

        ctx.LaunchRdp(
            "DEMO\tech",
            "copy-secret",
            width: 1024,
            height: 768,
            smartSizing: true,
            clipboardEnabled: true,
            autoReconnect: true,
            mapAllDrives: false,
            extraFolders: [],
            promptForCredentials: false,
            persistCredentials: false);

        Assert.Empty(_persistedCredentials);
    }

    [Fact]
    public void LaunchRdp_PersistCredentialsFalseWithPrompt_StillNeverPersistsAndWritesNoTermsrv()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("St. George, UT-Copy station", "10.32.4.18", isWindowsTail: true);

        ctx.LaunchRdp(
            string.Empty,
            string.Empty,
            width: 1024,
            height: 768,
            smartSizing: true,
            clipboardEnabled: true,
            autoReconnect: true,
            mapAllDrives: false,
            extraFolders: [],
            promptForCredentials: true,
            persistCredentials: false);

        Assert.Empty(_persistedCredentials);
        Assert.Empty(_termsrvWrites);
    }

    [Fact]
    public void LaunchRdp_DefaultArguments_StillPersistAndWriteTermsrv()
    {
        using var ctx = CreateContext();
        ctx.SelectTail("N100AA", "192.0.2.41", isWindowsTail: true);

        LaunchDefault(ctx);

        Assert.Single(_persistedCredentials);
        Assert.Equal(("test-user", "test-pass"), _persistedCredentials[0]);
        Assert.Single(_termsrvWrites);
    }
}

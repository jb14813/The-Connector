using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class IpcFtpHostCcsLaunchTests
{
    [Theory(Timeout = 10_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaunchCcsAsync_MapsProtocolCredentialsAndIdentity(bool sftpAvailable)
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-ipc-ccs-launch-");
        try
        {
            await using var host = new IpcFtpHost();
            LaunchSnapshot? observed = null;
            var clientCreations = 0;

            ConfigureInertLaunch(host);
            host.ClientFactoryForTest = snapshot =>
            {
                Interlocked.Increment(ref clientCreations);
                observed = snapshot;
                return new InstantConnectClient();
            };

            var identity = new SshHostKeyIdentity(
                "127.0.0.1",
                2022,
                "theconnector-ccs-tab-a",
                "N555AA CCS");

            var result = await host.LaunchCcsAsync(
                sftpAvailable,
                loopbackSftpPort: 2022,
                loopbackFtpPort: 2121,
                ccsUser: "real-ccs-user",
                ccsPass: "real-ccs-password",
                ftpSession: ("alg-user", "alg-token"),
                deviceName: "N555AA",
                localDir: tempRoot.FullName,
                ccsSftpHostKeyIdentity: identity);

            Assert.Equal((true, (string?)null), result);
            Assert.Equal(1, Volatile.Read(ref clientCreations));
            Assert.Equal(
                sftpAvailable
                    ? new LaunchSnapshot(
                        TransferProtocol.Sftp,
                        "ccs-sftp",
                        "127.0.0.1",
                        2022,
                        "real-ccs-user",
                        "real-ccs-password",
                        "CCS-N555AA",
                        tempRoot.FullName,
                        "/",
                        identity)
                    : new LaunchSnapshot(
                        TransferProtocol.Ftp,
                        "ccs-ftp",
                        "127.0.0.1",
                        2121,
                        "alg-user",
                        "alg-token",
                        "CCS-N555AA",
                        tempRoot.FullName,
                        "/",
                        null),
                observed);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchCcsAsync_FtpWithoutSessionCredentials_StopsBeforeSessionConstruction()
    {
        var localDir = Path.Combine(
            Path.GetTempPath(),
            $"tc-ipc-ccs-missing-{Guid.NewGuid():N}");
        try
        {
            await using var host = new IpcFtpHost();
            var configuredSessions = 0;
            var clientCreations = 0;
            host.SessionConfiguratorForTest = _ => Interlocked.Increment(ref configuredSessions);
            host.ClientFactoryForTest = _ =>
            {
                Interlocked.Increment(ref clientCreations);
                return new InstantConnectClient();
            };

            var result = await host.LaunchCcsAsync(
                sftpAvailable: false,
                loopbackSftpPort: 2022,
                loopbackFtpPort: 2121,
                ccsUser: "real-ccs-user",
                ccsPass: "real-ccs-password",
                ftpSession: null,
                deviceName: "N555AA",
                localDir: localDir);

            Assert.Equal((false, "CCS FTP session credentials not available"), result);
            Assert.Equal(0, Volatile.Read(ref configuredSessions));
            Assert.Equal(0, Volatile.Read(ref clientCreations));
            Assert.False(Directory.Exists(localDir));
        }
        finally
        {
            if (Directory.Exists(localDir)) Directory.Delete(localDir, recursive: true);
        }
    }

    private static void ConfigureInertLaunch(IpcFtpHost host)
    {
        host.SessionConfiguratorForTest = session =>
        {
            session.PipeHostFactory = (_, _, _) => new FakePipeHost();
            session.SpawnFzConnectorOverride = _ => { };
        };
    }
}

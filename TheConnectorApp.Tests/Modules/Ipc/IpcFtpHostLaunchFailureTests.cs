using System;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class IpcFtpHostLaunchFailureTests
{
    [Fact(Timeout = 10_000)]
    public async Task LaunchMainAsync_ConfiguratorThrows_ReturnsFailure()
    {
        IpcSession? configuredSession = null;
        await using var host = new IpcFtpHost
        {
            SessionConfiguratorForTest = session =>
            {
                configuredSession = session;
                throw new InvalidOperationException("configuration failed");
            },
        };

        var (success, error) = await host.LaunchMainAsync(
            targetIp: "127.0.0.1",
            user: "user",
            password: "password",
            deviceName: "N123AA",
            localDir: AppContext.BaseDirectory,
            ct: CancellationToken.None);

        Assert.False(success);
        Assert.Equal("configuration failed", error);
        Assert.NotNull(configuredSession);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => configuredSession!.StartAsync(
            TransferProtocol.Sftp,
            "127.0.0.1",
            22,
            "user",
            "password"));
    }
}

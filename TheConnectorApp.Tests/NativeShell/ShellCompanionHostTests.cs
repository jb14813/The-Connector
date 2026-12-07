using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection(CredentialStoreTestCollection.Name)]
public class ShellCompanionHostTests : IClassFixture<IsolatedRdpTrackingFixture>
{

    [Fact]
    public async Task CanceledPresentationDoesNotReserveAndRevokedHostCannotLaunch()
    {
        var source = new ControlledShellSource();
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        using var context = new ConnectionContext(null, new ProcessLauncherModule(messaging, new TestProcessStarter().Start),
            new PortManager(), shellSource: source);
        await using var host = new ShellCompanionHost(context, context.ShellSessions, new TerminalCompanionLauncher());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.PresentAsync(new CancellationToken(true)));
        Assert.Equal(0, source.OpenCalls);
        host.Revoke(ShellCompanionStopReason.ContextRemoved);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.PresentAsync(CancellationToken.None));
        Assert.True(context.ShellSessions.IsAvailable);
        Assert.Equal(0, context.ShellSessions.ReservedCount);
    }
}

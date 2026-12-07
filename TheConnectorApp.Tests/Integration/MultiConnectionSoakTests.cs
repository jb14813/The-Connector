using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TheConnectorApp.Modules;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Integration;

public sealed class MultiConnectionSoakTests
{
    private const int TabCount = 4;
    private const int Cycles = 3;

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentTabs_ConnectDisconnectRetargetAndReconnect_StayIsolated()
    {
        for (var cycle = 0; cycle < Cycles; cycle++)
        {
            await RunCycleAsync(cycle);
        }
    }

    private static async Task RunCycleAsync(int cycle)
    {
        var portManager = new PortManager();
        var messaging = new MessagingModule(null, new TestMessageDisplay());
        var processLauncher = new ProcessLauncherModule(messaging, new TestProcessStarter().Start);
        var contexts = new List<ConnectionContext>();
        var calls = Enumerable.Range(0, TabCount)
            .Select(_ => new ConcurrentQueue<ConnectCall>())
            .ToArray();

        try
        {
            for (var tab = 0; tab < TabCount; tab++)
            {
                var capturedTab = tab;
                var context = new ConnectionContext(
                    null,
                    processLauncher,
                    portManager,
                    pingProbe: new ImmediateOfflinePingProbe());
                context.ConfigureSshConnectForTest(async (ip, user, password) =>
                {
                    calls[capturedTab].Enqueue(new ConnectCall(ip, user, password));
                    await Task.Yield();
                    return new SshConnectResult(true, null);
                });
                context.SelectTail(
                    InitialTail(cycle, tab),
                    InitialIp(cycle, tab),
                    isWindowsTail: false);
                contexts.Add(context);
            }

            await Task.WhenAll(contexts.Select((context, tab) =>
                context.RequestConnect(InitialUser(cycle, tab), InitialPassword(cycle, tab))))
                .WaitAsync(TimeSpan.FromSeconds(15));

            var initialPorts = contexts.Select(context =>
                Assert.IsType<TunnelPorts>(context.CurrentTunnelPorts)).ToArray();

            Assert.Equal(TabCount, contexts.Select(context => context.TabSlug).Distinct().Count());
            Assert.Equal(TabCount * 5, initialPorts.SelectMany(EndpointKeys).Distinct().Count());
            for (var tab = 0; tab < TabCount; tab++)
            {
                Assert.Equal(ConnectionPhase.Connected, contexts[tab].Phase);
                Assert.Equal(InitialTail(cycle, tab), contexts[tab].Tail);
                Assert.Equal(InitialIp(cycle, tab), contexts[tab].TargetIp);
                Assert.Equal(
                    new[] { new ConnectCall(InitialIp(cycle, tab), InitialUser(cycle, tab), InitialPassword(cycle, tab)) },
                    calls[tab].ToArray());
            }

            // A single-tab disconnect must not alter any sibling's phase,
            // target, or stable endpoint snapshot.
            contexts[0].RequestDisconnect();
            Assert.Equal(ConnectionPhase.Disconnected, contexts[0].Phase);
            Assert.Null(contexts[0].CurrentTunnelPorts);
            for (var tab = 1; tab < TabCount; tab++)
            {
                Assert.Equal(ConnectionPhase.Connected, contexts[tab].Phase);
                Assert.Equal(InitialTail(cycle, tab), contexts[tab].Tail);
                Assert.Equal(initialPorts[tab], contexts[tab].CurrentTunnelPorts);
            }

            foreach (var context in contexts.Skip(1))
            {
                context.RequestDisconnect();
            }

            Assert.All(contexts, context =>
            {
                Assert.Equal(ConnectionPhase.Disconnected, context.Phase);
                Assert.Null(context.CurrentTunnelPorts);
                Assert.False(context.IsSelectionLocked);
            });

            for (var tab = 0; tab < TabCount; tab++)
            {
                contexts[tab].SelectTail(
                    ReplacementTail(cycle, tab),
                    ReplacementIp(cycle, tab),
                    isWindowsTail: false);
            }

            await Task.WhenAll(contexts.Select((context, tab) =>
                context.RequestConnect(ReplacementUser(cycle, tab), ReplacementPassword(cycle, tab))))
                .WaitAsync(TimeSpan.FromSeconds(15));

            for (var tab = 0; tab < TabCount; tab++)
            {
                Assert.Equal(ConnectionPhase.Connected, contexts[tab].Phase);
                Assert.Equal(ReplacementTail(cycle, tab), contexts[tab].Tail);
                Assert.Equal(ReplacementIp(cycle, tab), contexts[tab].TargetIp);
                Assert.Equal(initialPorts[tab], contexts[tab].CurrentTunnelPorts);
                Assert.Equal(
                    new[]
                    {
                        new ConnectCall(InitialIp(cycle, tab), InitialUser(cycle, tab), InitialPassword(cycle, tab)),
                        new ConnectCall(ReplacementIp(cycle, tab), ReplacementUser(cycle, tab), ReplacementPassword(cycle, tab))
                    },
                    calls[tab].ToArray());
            }
        }
        finally
        {
            for (var index = contexts.Count - 1; index >= 0; index--)
            {
                contexts[index].Dispose();
            }
        }
    }

    private static IEnumerable<string> EndpointKeys(TunnelPorts ports)
    {
        yield return $"127.0.0.1:{ports.VncPort}";
        yield return $"{ports.SfcsHost}:{ports.SfcsPort}";
        yield return $"{ports.SfcsHost}:{ports.Http8080Port}";
        yield return $"127.0.0.1:{ports.CcsSftpPort}";
        yield return $"127.0.0.1:{ports.CcsFtpPort}";
    }

    private static string InitialTail(int cycle, int tab) => $"SOAK-{cycle:D2}-{tab:D2}-A";
    private static string ReplacementTail(int cycle, int tab) => $"SOAK-{cycle:D2}-{tab:D2}-B";
    private static string InitialIp(int cycle, int tab) => $"192.0.2.{1 + cycle * TabCount + tab}";
    private static string ReplacementIp(int cycle, int tab) => $"198.51.100.{1 + cycle * TabCount + tab}";
    private static string InitialUser(int cycle, int tab) => $"user-a-{cycle}-{tab}";
    private static string InitialPassword(int cycle, int tab) => $"pass-a-{cycle}-{tab}";
    private static string ReplacementUser(int cycle, int tab) => $"user-b-{cycle}-{tab}";
    private static string ReplacementPassword(int cycle, int tab) => $"pass-b-{cycle}-{tab}";

    private sealed record ConnectCall(string Ip, string User, string Password);
}

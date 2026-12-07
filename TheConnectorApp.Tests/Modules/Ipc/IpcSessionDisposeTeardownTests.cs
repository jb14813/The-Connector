using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class IpcSessionDisposeTeardownTests
{
    [Fact(Timeout = 10_000)]
    public async Task DisposeAsync_ClosesPipeWithoutSendingSessionCloseOrDisconnectedFrames()
    {
        await using var harness = new ReconnectTestHarness();
        await harness.StartAsync();

        harness.FakeHost.ClearSentFrames();

        await harness.Session.DisposeAsync();

        var wireFrames = harness.SentFrames
            .Select(frame => JsonSerializer.Serialize(frame, frame.GetType(), IpcJson.Options))
            .ToList();

        Assert.DoesNotContain(wireFrames, frame => frame.Contains("\"msg\":\"close_session\""));
        Assert.DoesNotContain(wireFrames, frame => frame.Contains("\"msg\":\"session_state\""));
    }

    [Fact(Timeout = 10_000)]
    public async Task DisposeAsync_WaitsForChildWithoutBlockingCaller_ThenKillsIt()
    {
        Process? child = null;
        Process? observer = null;
        IpcSession? session = null;
        Task? disposeTask = null;
        try
        {
            child = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new InvalidOperationException("Failed to start the test child process.");
            observer = Process.GetProcessById(child.Id);

            session = new IpcSession(
                "device",
                "session",
                Path.GetTempPath(),
                "/",
                "dispose-child-test",
                CancellationToken.None);
            var processField = typeof(IpcSession).GetField(
                "_fzProcess",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("IpcSession child-process field was not found.");
            processField.SetValue(session, child);

            Assert.False(observer.HasExited);

            disposeTask = session.DisposeAsync().AsTask();

            Assert.False(disposeTask.IsCompleted,
                "DisposeAsync must yield while granting the child its graceful-exit window.");
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(observer.WaitForExit(2_000), "DisposeAsync should terminate an unresponsive child.");
        }
        finally
        {
            if (disposeTask is not null)
            {
                try { await disposeTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
            else if (session is not null)
            {
                try { await session.DisposeAsync(); } catch { }
            }

            try
            {
                var cleanupProcess = observer ?? child;
                if (cleanupProcess is not null && !cleanupProcess.HasExited)
                {
                    cleanupProcess.Kill(entireProcessTree: true);
                    cleanupProcess.WaitForExit(2_000);
                }
            }
            catch { }

            observer?.Dispose();
            child?.Dispose();
        }
    }
}

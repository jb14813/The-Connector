using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class ProcessJobIntegrationTests
{
    [Fact(Timeout = 10_000)]
    public async Task JobClose_KillsChildWithinTimeout()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Job Object is Windows-only. Skip on non-Windows explicitly (as
            // a conditional, not an unconditional Skip), with a clear reason.
            return;
        }

        // xUnit's [Fact(Timeout=...)] only fires on async tests, so we wrap
        // the synchronous P/Invoke work in Task.Run. Semantics are identical:
        // spawn child, assign to job, dispose job, assert child dies fast.
        await Task.Run(() =>
        {
            using var job = ProcessJob.Create();
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to spawn test child");
            try
            {
                job.AssignProcess(child);
                Assert.False(child.HasExited);

                job.Dispose(); // closes the job handle → kernel kills child
                Assert.True(child.WaitForExit(2000), "Child should exit within 2s of job close");
                Assert.True(child.HasExited);
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(); } catch { }
            }
        });
    }
}

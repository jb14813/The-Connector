using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace TheConnectorApp.Tests.Integration;

public class WinFormsIntegrationTests
{
    // ── Concurrent write serialization ──────────────────────────────

    [Fact]
    public async Task ConcurrentWrites_WithSemaphore_NeverInterleave()
    {
        // Verifies the pattern used in FtpAlgEndpoint for clientStream
        // write serialization. Two writers share a SemaphoreSlim and write
        // complete lines to a MemoryStream. No line should be corrupted.
        using var ms = new MemoryStream();
        using var gate = new SemaphoreSlim(1, 1);

        var writerA = Task.Run(async () =>
        {
            for (int i = 0; i < 200; i++)
            {
                var bytes = Encoding.ASCII.GetBytes($"A{i:D4}\r\n");
                await gate.WaitAsync();
                try { await ms.WriteAsync(bytes); }
                finally { gate.Release(); }
            }
        });

        var writerB = Task.Run(async () =>
        {
            for (int i = 0; i < 200; i++)
            {
                var bytes = Encoding.ASCII.GetBytes($"B{i:D4}\r\n");
                await gate.WaitAsync();
                try { await ms.WriteAsync(bytes); }
                finally { gate.Release(); }
            }
        });

        await Task.WhenAll(writerA, writerB);

        ms.Position = 0;
        var output = Encoding.ASCII.GetString(ms.ToArray());
        var lines = output.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(400, lines.Length);
        foreach (var line in lines)
            Assert.Matches(@"^[AB]\d{4}$", line);
    }
}

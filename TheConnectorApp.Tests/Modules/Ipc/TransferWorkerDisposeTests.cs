using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class TransferWorkerDisposeTests
{
    [Fact(Timeout = 10_000)]
    public async Task DisposeAsync_DisposesClientBeforeWaitingForBlockedOperation()
    {
        var host = new FakePipeHost();
        var client = new DisposeUnblocksListClient();
        var worker = new TransferWorker(host, client, "session-1", "test", host.HostToken);
        worker.Start();
        host.FeedInbound(JsonDocument.Parse(
            """{"msg":"list","id":7,"session_id":"session-1","path":"/"}"""));

        var disposeTask = Task.CompletedTask;
        try
        {
            await client.ListEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            disposeTask = worker.DisposeAsync().AsTask();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(1, client.DisposeCalls);
        }
        finally
        {
            client.Release();
            try { await disposeTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            try { await worker.DisposeAsync(); } catch { }
            await host.DisposeAsync();
        }
    }

    private sealed class DisposeUnblocksListClient : ITransferClient
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCalls;

        public TaskCompletionSource ListEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool IsConnected => true;

        public void Connect() { }
        public void Disconnect() { }

        public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
        {
            ListEntered.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
            throw new ObjectDisposedException(nameof(DisposeUnblocksListClient));
        }

        public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct) => null;
        public void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void DeleteFile(string remotePath) { }
        public void DeleteDirectory(string remotePath) { }
        public void CreateDirectory(string remotePath) { }
        public void EnsureDirectory(string remotePath) { }
        public void Rename(string fromFullPath, string toFullPath) { }
        public void ChangePermissions(string remotePath, short octalMode) { }

        public void Release() => _release.TrySetResult();

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCalls);
            _release.TrySetResult();
        }
    }
}

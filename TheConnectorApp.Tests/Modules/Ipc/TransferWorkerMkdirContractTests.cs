using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class TransferWorkerMkdirContractTests
{
    [Fact]
    public async Task Upload_UsesEnsureDirectoryForParentPath_NotExactMkdir()
    {
        var localPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(localPath, new byte[] { 1, 2, 3 });
            var host = new FakePipeHost { RejectNonBlockingSends = true };
            var client = new DirectoryContractClient
            {
                ExactCreateDirectoryAction = _ => throw new IOException("exact mkdir should not be used for upload parents"),
                EnsureDirectoryAction = _ => { },
            };
            await using var worker = new TransferWorker(
                host,
                client,
                sessionId: "session-1",
                logTag: "test",
                parentToken: CancellationToken.None);

            worker.OnUpload(new UploadFrame(
                IpcMsg.Upload,
                Id: 42,
                SessionId: "session-1",
                RemotePath: "/logs/new/file.bin",
                LocalPath: localPath));

            Assert.Empty(client.ExactCreateDirectoryPaths);
            Assert.Equal(new[] { "/logs/new" }, client.EnsureDirectoryPaths);
            Assert.Equal(new[] { "/logs/new/file.bin" }, client.UploadedRemotePaths);
            var done = Assert.Single(host.SentFrames.OfType<TransferDoneFrame>());
            Assert.True(done.Success);
            var stateChanged = Assert.Single(host.SentFrames.OfType<RemoteStateChangedFrame>());
            Assert.Equal("/logs/new", stateChanged.Path);
        }
        finally
        {
            File.Delete(localPath);
        }
    }

    [Fact]
    public async Task ExplicitMkdir_UsesExactCreateDirectory_NotEnsureDirectory()
    {
        var host = new FakePipeHost();
        var client = new DirectoryContractClient
        {
            ExactCreateDirectoryAction = _ => { },
            EnsureDirectoryAction = _ => throw new IOException("ensure should not be used for explicit mkdir"),
        };
        await using var worker = new TransferWorker(
            host,
            client,
            sessionId: "session-1",
            logTag: "test",
            parentToken: CancellationToken.None);

        worker.OnMkdir(new MkdirFrame(
            IpcMsg.Mkdir,
            Id: 7,
            SessionId: "session-1",
            Path: "/logs/new"));

        Assert.Equal(new[] { "/logs/new" }, client.ExactCreateDirectoryPaths);
        Assert.Empty(client.EnsureDirectoryPaths);
        var result = Assert.Single(host.SentFrames.OfType<ResultFrame>());
        Assert.True(result.Success);
    }

    [Fact]
    public async Task ExplicitMkdir_ReshapedIOExceptionFailure_DoesNotRequestReconnect()
    {
        var host = new FakePipeHost();
        var supervisor = new FakeSupervisor();
        var client = new DirectoryContractClient
        {
            ExactCreateDirectoryAction = _ =>
                throw new IOException("SFTP mkdir did not complete (remote='/logs/existing')"),
        };
        await using var worker = new TransferWorker(
            host,
            client,
            sessionId: "session-1",
            logTag: "test",
            parentToken: CancellationToken.None)
        {
            _supervisor = supervisor,
        };

        worker.OnMkdir(new MkdirFrame(
            IpcMsg.Mkdir,
            Id: 8,
            SessionId: "session-1",
            Path: "/logs/existing"));

        var result = Assert.Single(host.SentFrames.OfType<ResultFrame>());
        Assert.False(result.Success);
        Assert.Contains("SFTP mkdir did not complete", result.Error);
        Assert.Null(supervisor.LastFault);
        Assert.False(worker._reconnectRequested);
    }

    private sealed class DirectoryContractClient : ITransferClient
    {
        public Action<string> ExactCreateDirectoryAction { get; set; } = _ => { };
        public Action<string> EnsureDirectoryAction { get; set; } = _ => { };
        public List<string> ExactCreateDirectoryPaths { get; } = new();
        public List<string> EnsureDirectoryPaths { get; } = new();
        public List<string> UploadedRemotePaths { get; } = new();

        public bool IsConnected => true;
        public void Connect() { }
        public void Disconnect() { }
        public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct)
            => Array.Empty<TransferFileInfo>();
        public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct)
            => null;
        public void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct)
        {
            UploadedRemotePaths.Add(remotePath);
            onProgress(stream.Length);
        }
        public void DeleteFile(string remotePath) { }
        public void DeleteDirectory(string remotePath) { }
        public void CreateDirectory(string remotePath)
        {
            ExactCreateDirectoryPaths.Add(remotePath);
            ExactCreateDirectoryAction(remotePath);
        }
        public void EnsureDirectory(string remotePath)
        {
            EnsureDirectoryPaths.Add(remotePath);
            EnsureDirectoryAction(remotePath);
        }
        public void Rename(string fromFullPath, string toFullPath) { }
        public void ChangePermissions(string remotePath, short octalMode) { }
        public void Dispose() { }
    }
}

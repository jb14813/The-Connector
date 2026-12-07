using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class TransferWorkerDownloadContractTests
{
    private static readonly byte[] RemotePayload = [1, 2, 3, 4, 5, 6];

    [Fact(Timeout = 10_000)]
    public async Task Download_RemoteFileMissing_ReportsFailureWithoutCreatingLocalFile()
    {
        await using var harness = await DownloadHarness.CreateAsync(remotePayload: null);
        var localPath = harness.GetLocalPath("missing", "file.bin");

        harness.FeedDownload(id: 21, remotePath: "/remote/file.bin", localPath);
        var done = await harness.WaitForDoneAsync(id: 21);

        Assert.False(done.Success);
        Assert.Equal("Remote file not found", done.Error);
        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.False(File.Exists(localPath));
        Assert.Empty(harness.Host.SentFrames.OfType<FileExistsFrame>());
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_NewLocalFile_WritesRemoteBytesAndReportsProgress()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var localPath = harness.GetLocalPath("new", "file.bin");

        harness.FeedDownload(id: 22, remotePath: "/remote/file.bin", localPath);
        var done = await harness.WaitForDoneAsync(id: 22);
        await harness.WaitForFileReleasedAsync(localPath);

        Assert.True(done.Success);
        Assert.Null(done.Error);
        Assert.Equal(RemotePayload, File.ReadAllBytes(localPath));
        Assert.Equal(1, harness.Client.DownloadCalls);
        Assert.Equal("/remote/file.bin", harness.Client.LastRemotePath);
        Assert.Equal(localPath, harness.Client.LastLocalStreamPath);
        Assert.Equal(0, harness.Client.LastResumeFrom);
        Assert.Equal(0, harness.Client.StreamPositionAtCall);
        Assert.Empty(harness.Host.SentFrames.OfType<FileExistsFrame>());
        var progress = Assert.Single(harness.Host.SentFrames.OfType<TransferProgressFrame>());
        Assert.Equal(22, progress.Id);
        Assert.Equal(6, progress.Bytes);
        Assert.Equal(6, progress.TotalSize);
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_ResumeReply_AppendsFromExistingLocalLength()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var localPath = harness.CreateLocalFile("resume", "file.bin", [1, 2, 3]);

        harness.FeedDownload(id: 23, remotePath: "/remote/file.bin", localPath);
        var conflict = await harness.WaitForConflictAsync(id: 23);
        Assert.True(conflict.Download);
        Assert.Equal("session-1", conflict.SessionId);
        Assert.Equal(localPath, conflict.LocalPath);
        Assert.Equal(3, conflict.LocalSize);
        Assert.Equal("file.bin", conflict.RemoteName);
        Assert.Equal(6, conflict.RemoteSize);
        Assert.True(conflict.CanResume);

        harness.FeedFileExistsReply(id: 23, action: "resume", newName: null);
        var done = await harness.WaitForDoneAsync(id: 23);
        await harness.WaitForFileReleasedAsync(localPath);

        Assert.True(done.Success);
        Assert.Equal(RemotePayload, File.ReadAllBytes(localPath));
        Assert.Equal(1, harness.Client.DownloadCalls);
        Assert.Equal(3, harness.Client.LastResumeFrom);
        Assert.Equal(3, harness.Client.StreamPositionAtCall);
        var progress = Assert.Single(harness.Host.SentFrames.OfType<TransferProgressFrame>());
        Assert.Equal(6, progress.Bytes);
        Assert.Equal(6, progress.TotalSize);
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_RenameReply_PreservesOriginalAndWritesNamedTarget()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var originalPath = harness.CreateLocalFile("rename", "file.bin", [9, 9]);
        var renamedPath = harness.GetLocalPath("rename", "copy.bin");

        harness.FeedDownload(id: 24, remotePath: "/remote/file.bin", originalPath);
        await harness.WaitForConflictAsync(id: 24);
        harness.FeedFileExistsReply(id: 24, action: "rename", newName: "copy.bin");
        var done = await harness.WaitForDoneAsync(id: 24);
        await harness.WaitForFileReleasedAsync(renamedPath);

        Assert.True(done.Success);
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(originalPath));
        Assert.Equal(RemotePayload, File.ReadAllBytes(renamedPath));
        Assert.Equal(1, harness.Client.DownloadCalls);
        Assert.Equal(renamedPath, harness.Client.LastLocalStreamPath);
        Assert.Equal(0, harness.Client.LastResumeFrom);
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_RenameReplyWithParentTraversal_RejectsWithoutEscapingLocalDirectory()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var originalPath = harness.CreateLocalFile("rename-traversal", "file.bin", [9, 9]);
        var escapedPath = harness.GetLocalPath("escaped.bin");

        harness.FeedDownload(id: 27, remotePath: "/remote/file.bin", originalPath);
        await harness.WaitForConflictAsync(id: 27);
        harness.FeedFileExistsReply(id: 27, action: "rename", newName: @"..\escaped.bin");
        var done = await harness.WaitForDoneAsync(id: 27);

        Assert.False(done.Success);
        Assert.Equal("Rename requested with an invalid file name", done.Error);
        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(originalPath));
        Assert.False(File.Exists(escapedPath));
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_RenameReplyWithRootedPath_RejectsWithoutEscapingLocalDirectory()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var originalPath = harness.CreateLocalFile("rename-rooted", "file.bin", [9, 9]);
        var escapedPath = harness.GetLocalPath("rooted-escaped.bin");

        harness.FeedDownload(id: 28, remotePath: "/remote/file.bin", originalPath);
        await harness.WaitForConflictAsync(id: 28);
        harness.FeedFileExistsReply(id: 28, action: "rename", newName: escapedPath);
        var done = await harness.WaitForDoneAsync(id: 28);

        Assert.False(done.Success);
        Assert.Equal("Rename requested with an invalid file name", done.Error);
        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(originalPath));
        Assert.False(File.Exists(escapedPath));
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_RenameReplyWithSubdirectory_RejectsInsteadOfChangingDirectory()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var originalPath = harness.CreateLocalFile("rename-subdirectory", "file.bin", [9, 9]);
        var nestedPath = harness.GetLocalPath("rename-subdirectory", "nested", "copy.bin");

        harness.FeedDownload(id: 29, remotePath: "/remote/file.bin", originalPath);
        await harness.WaitForConflictAsync(id: 29);
        harness.FeedFileExistsReply(id: 29, action: "rename", newName: @"nested\copy.bin");
        var done = await harness.WaitForDoneAsync(id: 29);

        Assert.False(done.Success);
        Assert.Equal("Rename requested with an invalid file name", done.Error);
        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(originalPath));
        Assert.False(File.Exists(nestedPath));
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_RenameReplyWithoutName_RejectsWithoutWriting()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var originalPath = harness.CreateLocalFile("rename-missing", "file.bin", [9, 9]);

        harness.FeedDownload(id: 25, remotePath: "/remote/file.bin", originalPath);
        await harness.WaitForConflictAsync(id: 25);
        harness.FeedFileExistsReply(id: 25, action: "rename", newName: null);
        var done = await harness.WaitForDoneAsync(id: 25);

        Assert.False(done.Success);
        Assert.Equal("Rename requested but no new name supplied", done.Error);
        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(originalPath));
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_CancelWhileWaitingForConflict_ReportsCancelledWithoutWriting()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var originalPath = harness.CreateLocalFile("cancel", "file.bin", [9, 9]);

        harness.FeedDownload(id: 26, remotePath: "/remote/file.bin", originalPath);
        await harness.WaitForConflictAsync(id: 26);
        harness.FeedCancel(id: 26);
        var done = await harness.WaitForDoneAsync(id: 26);

        Assert.False(done.Success);
        Assert.Equal("Cancelled", done.Error);
        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(originalPath));
    }

    [Fact(Timeout = 10_000)]
    public async Task Download_WrongConflictReplyId_IsIgnoredUntilMatchingReply()
    {
        await using var harness = await DownloadHarness.CreateAsync(RemotePayload);
        var localPath = harness.CreateLocalFile("correlation", "file.bin", [1, 2, 3]);

        harness.FeedDownload(id: 30, remotePath: "/remote/file.bin", localPath);
        await harness.WaitForConflictAsync(id: 30);

        harness.DeliverFileExistsReply(id: 300, action: "skip", newName: null);

        Assert.Equal(0, harness.Client.DownloadCalls);
        Assert.Empty(harness.Host.SentFrames.OfType<TransferDoneFrame>());

        harness.DeliverFileExistsReply(id: 30, action: "resume", newName: null);
        var done = await harness.WaitForDoneAsync(id: 30);
        await harness.WaitForFileReleasedAsync(localPath);

        Assert.True(done.Success);
        Assert.Equal(RemotePayload, File.ReadAllBytes(localPath));
        Assert.Equal(1, harness.Client.DownloadCalls);
        Assert.Equal(3, harness.Client.LastResumeFrom);
    }

    private sealed class DownloadHarness : IAsyncDisposable
    {
        private readonly string _testRoot = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-DownloadTests-{Guid.NewGuid():N}");
        private readonly CancellationTokenSource _parentCts = new();
        private readonly TransferWorker _worker;

        private DownloadHarness(byte[]? remotePayload)
        {
            Directory.CreateDirectory(_testRoot);
            Host = new FakePipeHost();
            Client = new DownloadClient(remotePayload);
            _worker = new TransferWorker(
                Host,
                Client,
                sessionId: "session-1",
                logTag: "download-contract-test",
                parentToken: _parentCts.Token);
        }

        public FakePipeHost Host { get; }
        public DownloadClient Client { get; }

        public static async Task<DownloadHarness> CreateAsync(byte[]? remotePayload)
        {
            var harness = new DownloadHarness(remotePayload);
            try
            {
                await harness.Host.StartAsync();
                harness._worker.Start();
                return harness;
            }
            catch
            {
                await harness.DisposeAsync();
                throw;
            }
        }

        public string GetLocalPath(params string[] segments)
        {
            var path = _testRoot;
            foreach (var segment in segments)
            {
                path = Path.Combine(path, segment);
            }
            return path;
        }

        public string CreateLocalFile(string directoryName, string fileName, byte[] bytes)
        {
            var path = GetLocalPath(directoryName, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public void FeedDownload(int id, string remotePath, string localPath)
        {
            var json = JsonSerializer.Serialize(new
            {
                msg = "download",
                id,
                session_id = "session-1",
                remote_path = remotePath,
                local_path = localPath,
            });
            Host.FeedInbound(JsonDocument.Parse(json));
        }

        public void FeedFileExistsReply(int id, string action, string? newName)
        {
            var json = JsonSerializer.Serialize(new
            {
                msg = "file_exists_reply",
                id,
                action,
                new_name = newName,
            });
            Host.FeedInbound(JsonDocument.Parse(json));
        }

        public void DeliverFileExistsReply(int id, string action, string? newName) =>
            _worker.OnFileExistsReply(new FileExistsReplyFrame(
                IpcMsg.FileExistsReply,
                id,
                action,
                newName));

        public void FeedCancel(int id)
        {
            var json = JsonSerializer.Serialize(new
            {
                msg = "cancel",
                id,
                session_id = "session-1",
            });
            Host.FeedInbound(JsonDocument.Parse(json));
        }

        public Task<FileExistsFrame> WaitForConflictAsync(int id) =>
            Host.WaitForSentFrameAsync<FileExistsFrame>(
                frame => frame.Id == id,
                TimeSpan.FromSeconds(3),
                $"file_exists id={id}");

        public Task<TransferDoneFrame> WaitForDoneAsync(int id) =>
            Host.WaitForSentFrameAsync<TransferDoneFrame>(
                frame => frame.Id == id,
                TimeSpan.FromSeconds(3),
                $"transfer_done id={id}");

        public async Task WaitForFileReleasedAsync(string path)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            IOException? lastError = null;

            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.None);
                    return;
                }
                catch (IOException ex)
                {
                    lastError = ex;
                    await Task.Delay(10);
                }
            }

            throw new TimeoutException(
                $"Downloaded file '{path}' was not released within 3 seconds.",
                lastError);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _parentCts.Cancel();
                Host.CompleteInbound();
                await _worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                try { await Host.DisposeAsync(); } catch { }
                _parentCts.Dispose();
                if (Directory.Exists(_testRoot))
                {
                    Directory.Delete(_testRoot, recursive: true);
                }
            }
        }
    }

    private sealed class DownloadClient : ITransferClient
    {
        private static readonly DateTime RemoteLastWriteUtc =
            new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        private readonly byte[]? _remotePayload;

        public DownloadClient(byte[]? remotePayload) => _remotePayload = remotePayload;

        public int DownloadCalls { get; private set; }
        public string? LastRemotePath { get; private set; }
        public string? LastLocalStreamPath { get; private set; }
        public long LastResumeFrom { get; private set; }
        public long StreamPositionAtCall { get; private set; }

        public bool IsConnected => true;
        public void Connect() { }
        public void Disconnect() { }
        public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct) => [];
        public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return _remotePayload is null
                ? null
                : (_remotePayload.LongLength, RemoteLastWriteUtc);
        }

        public void DownloadFile(
            string remotePath,
            Stream stream,
            long resumeFrom,
            Action<long> onProgress,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_remotePayload is null)
            {
                throw new InvalidOperationException("DownloadFile must not run for a missing remote file.");
            }

            DownloadCalls++;
            LastRemotePath = remotePath;
            LastLocalStreamPath = (stream as FileStream)?.Name;
            LastResumeFrom = resumeFrom;
            StreamPositionAtCall = stream.Position;

            var remaining = _remotePayload.AsSpan(checked((int)resumeFrom));
            stream.Write(remaining);
            onProgress(remaining.Length);
        }

        public void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void DeleteFile(string remotePath) { }
        public void DeleteDirectory(string remotePath) { }
        public void CreateDirectory(string remotePath) { }
        public void EnsureDirectory(string remotePath) { }
        public void Rename(string fromFullPath, string toFullPath) { }
        public void ChangePermissions(string remotePath, short octalMode) { }
        public void Dispose() { }
    }
}

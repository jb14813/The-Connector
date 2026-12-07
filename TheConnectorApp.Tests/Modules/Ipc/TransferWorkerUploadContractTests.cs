using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class TransferWorkerUploadContractTests
{
    [Fact(Timeout = 10_000)]
    public async Task Upload_FileExistsFrame_UsesInvariantUtcTimestamps()
    {
        var localPath = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-UploadTimestamp-{Guid.NewGuid():N}.bin");
        var localTime = new DateTime(2026, 8, 14, 12, 34, 56, DateTimeKind.Utc);
        var remoteTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await using var host = new FakePipeHost();
        var client = new UploadClient
        {
            RemoteInfo = (5, remoteTime),
        };
        await using var worker = new TransferWorker(
            host,
            client,
            sessionId: "session-1",
            logTag: "upload-timestamp-test",
            parentToken: CancellationToken.None);
        Task? uploadTask = null;

        try
        {
            File.WriteAllBytes(localPath, [1, 2, 3]);
            File.SetLastWriteTimeUtc(localPath, localTime);

            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
                uploadTask = Task.Run(() => worker.OnUpload(new UploadFrame(
                    IpcMsg.Upload,
                    Id: 33,
                    SessionId: "session-1",
                    RemotePath: "/logs/file.bin",
                    LocalPath: localPath)));
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }

            var conflict = await host.WaitForSentFrameAsync<FileExistsFrame>(
                frame => frame.Id == 33,
                TimeSpan.FromSeconds(3),
                "file_exists id=33");
            Assert.Equal("2026-08-14T12:34:56Z", conflict.LocalTime);
            Assert.Equal("2025-01-02T03:04:05Z", conflict.RemoteTime);

            worker.OnFileExistsReply(new FileExistsReplyFrame(
                IpcMsg.FileExistsReply,
                Id: 33,
                Action: IpcFileExistsAction.Skip,
                NewName: null));
            await uploadTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            if (uploadTask is { IsCompleted: false })
            {
                worker.OnCancel(new CancelFrame(IpcMsg.Cancel, 33, "session-1"));
            }

            if (uploadTask is not null)
            {
                try { await uploadTask.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* preserve the primary test failure */ }
            }

            File.Delete(localPath);
        }
    }

    [Theory(Timeout = 10_000)]
    [InlineData("skip", 8, 5, 1, 0, false, false, 0)]
    [InlineData("overwrite", 8, 5, 0, 0, true, true, 0)]
    [InlineData("overwrite_newer", 8, 5, 1, 0, true, true, 0)]
    [InlineData("overwrite_newer", 8, 5, 0, 0, false, false, 0)]
    [InlineData("overwrite_newer", 8, 5, 0, 1, false, false, 0)]
    [InlineData("overwrite_size", 8, 5, 0, 0, true, true, 0)]
    [InlineData("overwrite_size", 8, 8, 0, 0, false, false, 0)]
    [InlineData("overwrite_size_or_newer", 8, 5, 0, 1, true, true, 0)]
    [InlineData("overwrite_size_or_newer", 8, 8, 1, 0, true, true, 0)]
    [InlineData("overwrite_size_or_newer", 8, 8, 0, 0, false, false, 0)]
    [InlineData("overwrite_size_or_newer", 8, 8, 0, 1, false, false, 0)]
    [InlineData("resume", 8, 5, 0, 0, true, false, 5)]
    [InlineData("resume", 8, 8, 0, 0, false, false, 0)]
    [InlineData("future_action", 8, 5, 0, 0, false, false, 0)]
    public async Task Upload_FileExistsAction_MapsMetadataToTransferContract(
        string action,
        int localSize,
        int remoteSize,
        int localMinute,
        int remoteMinute,
        bool expectedUpload,
        bool expectedCanOverride,
        long expectedResumeFrom)
    {
        var localPath = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-UploadAction-{Guid.NewGuid():N}.bin");
        var baseline = new DateTime(2026, 1, 2, 3, 4, 0, DateTimeKind.Utc);
        await using var host = new FakePipeHost();
        var client = new UploadClient
        {
            RemoteInfo = (remoteSize, baseline.AddMinutes(remoteMinute)),
        };
        await using var worker = new TransferWorker(
            host,
            client,
            sessionId: "session-1",
            logTag: "upload-action-test",
            parentToken: CancellationToken.None);
        Task? uploadTask = null;

        try
        {
            File.WriteAllBytes(localPath, new byte[localSize]);
            File.SetLastWriteTimeUtc(localPath, baseline.AddMinutes(localMinute));
            uploadTask = Task.Run(() => worker.OnUpload(new UploadFrame(
                IpcMsg.Upload,
                Id: 32,
                SessionId: "session-1",
                RemotePath: "/logs/file.bin",
                LocalPath: localPath)));

            var conflict = await host.WaitForSentFrameAsync<FileExistsFrame>(
                frame => frame.Id == 32,
                TimeSpan.FromSeconds(3),
                "file_exists id=32");
            Assert.Equal(localSize, conflict.LocalSize);
            Assert.Equal(remoteSize, conflict.RemoteSize);
            Assert.True(conflict.CanResume);

            worker.OnFileExistsReply(new FileExistsReplyFrame(
                IpcMsg.FileExistsReply,
                Id: 32,
                Action: action,
                NewName: null));
            await uploadTask.WaitAsync(TimeSpan.FromSeconds(3));

            var done = Assert.Single(host.SentFrames.OfType<TransferDoneFrame>());
            Assert.True(done.Success);
            Assert.Null(done.Error);

            if (expectedUpload)
            {
                Assert.Equal(new[] { "/logs" }, client.EnsuredDirectories);
                Assert.Equal(new[] { "/logs/file.bin" }, client.UploadedRemotePaths);
                Assert.Equal(new[] { expectedCanOverride }, client.UploadCanOverrideValues);
                Assert.Equal(new[] { expectedResumeFrom }, client.UploadResumeFromValues);
                Assert.Equal(new[] { expectedResumeFrom }, client.UploadStreamPositions);
                Assert.Contains(
                    host.SentFrames.OfType<RemoteStateChangedFrame>(),
                    frame => frame.Path == "/logs");
            }
            else
            {
                Assert.Empty(client.EnsuredDirectories);
                Assert.Empty(client.UploadedRemotePaths);
                Assert.Empty(client.UploadCanOverrideValues);
                Assert.Empty(client.UploadResumeFromValues);
                Assert.Empty(client.UploadStreamPositions);
                Assert.Empty(host.SentFrames.OfType<RemoteStateChangedFrame>());
            }
        }
        finally
        {
            if (uploadTask is { IsCompleted: false })
            {
                worker.OnCancel(new CancelFrame(IpcMsg.Cancel, 32, "session-1"));
            }

            if (uploadTask is not null)
            {
                try { await uploadTask.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* preserve the primary test failure */ }
            }

            File.Delete(localPath);
        }
    }

    [Theory(Timeout = 10_000)]
    [InlineData("../escaped.bin", false, null)]
    [InlineData(@"..\escaped.bin", false, null)]
    [InlineData("/escaped.bin", false, null)]
    [InlineData("nested/escaped.bin", false, null)]
    [InlineData(".", false, null)]
    [InlineData("..", false, null)]
    [InlineData("bad\0name.bin", false, null)]
    [InlineData("copy:backup.bin", true, "/logs/copy:backup.bin")]
    public async Task Upload_RenameReply_AllowsOnlySingleRemotePathSegment(
        string newName,
        bool expectedSuccess,
        string? expectedRemotePath)
    {
        var localPath = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-UploadRename-{Guid.NewGuid():N}.bin");
        await using var host = new FakePipeHost();
        var client = new UploadClient();
        await using var worker = new TransferWorker(
            host,
            client,
            sessionId: "session-1",
            logTag: "upload-contract-test",
            parentToken: CancellationToken.None);
        Task? uploadTask = null;

        try
        {
            File.WriteAllBytes(localPath, [1, 2, 3]);
            uploadTask = Task.Run(() => worker.OnUpload(new UploadFrame(
                IpcMsg.Upload,
                Id: 31,
                SessionId: "session-1",
                RemotePath: "/logs/file.bin",
                LocalPath: localPath)));

            var conflict = await host.WaitForSentFrameAsync<FileExistsFrame>(
                frame => frame.Id == 31,
                TimeSpan.FromSeconds(3),
                "file_exists id=31");
            Assert.Equal("file.bin", conflict.RemoteName);

            worker.OnFileExistsReply(new FileExistsReplyFrame(
                IpcMsg.FileExistsReply,
                Id: 31,
                Action: IpcFileExistsAction.Rename,
                NewName: newName));
            await uploadTask.WaitAsync(TimeSpan.FromSeconds(3));

            var done = Assert.Single(host.SentFrames.OfType<TransferDoneFrame>());
            Assert.Equal(expectedSuccess, done.Success);
            if (expectedSuccess)
            {
                Assert.Null(done.Error);
                Assert.Equal(new[] { "/logs" }, client.EnsuredDirectories);
                Assert.Equal(new[] { expectedRemotePath }, client.UploadedRemotePaths);
                Assert.Equal(new[] { false }, client.UploadCanOverrideValues);
            }
            else
            {
                Assert.Equal("Rename requested with an invalid file name", done.Error);
                Assert.Empty(client.EnsuredDirectories);
                Assert.Empty(client.UploadedRemotePaths);
                Assert.Empty(client.UploadCanOverrideValues);
            }
        }
        finally
        {
            if (uploadTask is { IsCompleted: false })
            {
                worker.OnCancel(new CancelFrame(IpcMsg.Cancel, 31, "session-1"));
            }

            if (uploadTask is not null)
            {
                try { await uploadTask.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch { /* preserve the primary test failure */ }
            }

            File.Delete(localPath);
        }
    }

    private sealed class UploadClient : ITransferClient
    {
        public (long Size, DateTime LastWriteUtc)? RemoteInfo { get; init; } =
            (5, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        public List<string> EnsuredDirectories { get; } = new();
        public List<string> UploadedRemotePaths { get; } = new();
        public List<bool> UploadCanOverrideValues { get; } = new();
        public List<long> UploadResumeFromValues { get; } = new();
        public List<long> UploadStreamPositions { get; } = new();

        public bool IsConnected => true;
        public void Connect() { }
        public void Disconnect() { }
        public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct) => [];
        public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct) =>
            RemoteInfo;
        public void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void UploadFile(
            Stream stream,
            string remotePath,
            bool canOverride,
            long resumeFrom,
            Action<long> onProgress,
            CancellationToken ct)
        {
            UploadedRemotePaths.Add(remotePath);
            UploadCanOverrideValues.Add(canOverride);
            UploadResumeFromValues.Add(resumeFrom);
            UploadStreamPositions.Add(stream.Position);
        }
        public void DeleteFile(string remotePath) { }
        public void DeleteDirectory(string remotePath) { }
        public void CreateDirectory(string remotePath) { }
        public void EnsureDirectory(string remotePath) => EnsuredDirectories.Add(remotePath);
        public void Rename(string fromFullPath, string toFullPath) { }
        public void ChangePermissions(string remotePath, short octalMode) { }
        public void Dispose() { }
    }
}

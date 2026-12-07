using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class TransferWorkerMutationContractTests
{
    [Fact]
    public async Task List_MapsMetadataToExactResultFrame()
    {
        await using var host = new FakePipeHost();
        string? requestedPath = null;
        var client = new MutationClient
        {
            ListDirectoryAction = (path, _) =>
            {
                requestedPath = path;
                return
                [
                    new TransferFileInfo(
                        "flight.log",
                        Size: 1234,
                        IsDirectory: false,
                        new DateTime(2026, 8, 14, 12, 34, 56, DateTimeKind.Utc),
                        PermissionsText: "-rw-r--r--",
                        Owner: "operator"),
                    new TransferFileInfo(
                        "archive",
                        Size: 0,
                        IsDirectory: true,
                        new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                        PermissionsText: null,
                        Owner: null),
                ];
            },
        };
        await using var worker = CreateWorker(host, client);

        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");

            worker.OnList(new ListFrame(
                "list",
                Id: 10,
                SessionId: "session-1",
                Path: "/logs"));

            Assert.Equal("/logs", requestedPath);
            var result = Assert.Single(host.SentFrames.OfType<ListResultFrame>());
            Assert.Equal(10, result.Id);
            Assert.True(result.Success);
            Assert.Null(result.Error);
            Assert.Equal("/logs", result.Path);
            Assert.Equal(
                [
                    new ListEntry("flight.log", 1234, false, "2026-08-14T12:34:56Z", "-rw-r--r--", "operator"),
                    new ListEntry("archive", 0, true, "2025-01-02T03:04:05Z", null, null),
                ],
                result.Entries);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task List_OversizedSuccessReply_SendsCorrelatedBoundedFailure()
    {
        await using var host = new FakePipeHost();
        var attempts = new List<object>();
        host.SendBlockingStatusOverride = frame =>
        {
            attempts.Add(frame);
            return frame is ListResultFrame { Success: true }
                ? IpcSendStatus.FrameTooLarge
                : IpcSendStatus.Sent;
        };
        var client = new MutationClient
        {
            ListDirectoryAction = (_, _) =>
            [
                new TransferFileInfo(
                    "large-entry.bin",
                    Size: 1,
                    IsDirectory: false,
                    DateTime.UnixEpoch,
                    PermissionsText: null,
                    Owner: null),
            ],
        };
        await using var worker = CreateWorker(host, client);

        worker.OnList(new ListFrame(
            "list",
            Id: 41,
            SessionId: "session-oversized",
            Path: "/oversized"));

        Assert.Collection(
            attempts,
            frame =>
            {
                var success = Assert.IsType<ListResultFrame>(frame);
                Assert.True(success.Success);
                Assert.Equal(41, success.Id);
                Assert.Equal("/oversized", success.Path);
                Assert.Single(success.Entries);
            },
            frame =>
            {
                var failure = Assert.IsType<ListResultFrame>(frame);
                Assert.False(failure.Success);
                Assert.Equal(41, failure.Id);
                Assert.Equal(string.Empty, failure.Path);
                Assert.Empty(failure.Entries);
            });
        var delivered = Assert.Single(host.SentFrames);
        var result = Assert.IsType<ListResultFrame>(delivered);
        Assert.Equal(41, result.Id);
        Assert.False(result.Success);
        Assert.Equal(
            "Directory listing is too large to send (exceeds the 64 MiB IPC frame limit).",
            result.Error);
        Assert.Equal(string.Empty, result.Path);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public async Task Delete_DeletesEveryJoinedRemotePath_ThenReportsSuccess()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnDelete(new DeleteFrame(
            "delete",
            Id: 11,
            SessionId: "session-1",
            Path: "/logs",
            Files: ["first.txt", "second.txt"]));

        Assert.Equal(new[] { "/logs/first.txt", "/logs/second.txt" }, client.DeletedFiles);
        AssertSuccessfulResult(host, id: 11);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escaped.txt")]
    [InlineData("/escaped.txt")]
    [InlineData(@"..\escaped.txt")]
    [InlineData(@"\escaped.txt")]
    [InlineData("bad\0name")]
    public async Task Delete_InvalidRemoteName_RejectsEntireBatchWithoutCallingClient(string invalidName)
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnDelete(new DeleteFrame(
            "delete",
            Id: 18,
            SessionId: "session-1",
            Path: "/logs",
            Files: ["must-not-delete.txt", invalidName]));

        Assert.Empty(client.DeletedFiles);
        AssertFailedResult(host, id: 18, "Invalid remote name");
    }

    [Fact]
    public async Task Rmdir_JoinsParentAndDirectory_ThenReportsSuccess()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnRmdir(new RmdirFrame(
            "rmdir",
            Id: 12,
            SessionId: "session-1",
            Path: "/logs/",
            Dir: "old"));

        Assert.Equal(new[] { "/logs/old" }, client.DeletedDirectories);
        AssertSuccessfulResult(host, id: 12);
    }

    [Fact]
    public async Task Rmdir_InvalidRemoteName_RejectsWithoutCallingClient()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnRmdir(new RmdirFrame(
            "rmdir",
            Id: 19,
            SessionId: "session-1",
            Path: "/logs",
            Dir: "../escaped"));

        Assert.Empty(client.DeletedDirectories);
        AssertFailedResult(host, id: 19, "Invalid remote name");
    }

    [Fact]
    public async Task Rename_JoinsBothRemotePaths_ThenReportsSuccess()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnRename(new RenameFrame(
            "rename",
            Id: 13,
            SessionId: "session-1",
            FromPath: "/logs",
            FromName: "old.txt",
            ToPath: "/archive/",
            ToName: "new.txt"));

        var rename = Assert.Single(client.Renames);
        Assert.Equal("/logs/old.txt", rename.FromPath);
        Assert.Equal("/archive/new.txt", rename.ToPath);
        AssertSuccessfulResult(host, id: 13);
    }

    [Theory]
    [InlineData("../escaped.txt", "new.txt")]
    [InlineData("old.txt", @"..\escaped.txt")]
    public async Task Rename_InvalidRemoteName_RejectsWithoutCallingClient(
        string fromName,
        string toName)
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnRename(new RenameFrame(
            "rename",
            Id: 20,
            SessionId: "session-1",
            FromPath: "/logs",
            FromName: fromName,
            ToPath: "/archive",
            ToName: toName));

        Assert.Empty(client.Renames);
        AssertFailedResult(host, id: 20, "Invalid remote name");
    }

    [Fact]
    public async Task Chmod_ParsesOctalPermissionsAndReportsSuccess()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnChmod(new ChmodFrame(
            "chmod",
            Id: 14,
            SessionId: "session-1",
            Path: "/scripts",
            File: "run.sh",
            Perms: "0755"));

        var chmod = Assert.Single(client.PermissionChanges);
        Assert.Equal("/scripts/run.sh", chmod.Path);
        Assert.Equal((short)493, chmod.Mode);
        AssertSuccessfulResult(host, id: 14);
    }

    [Fact]
    public async Task Chmod_InvalidRemoteName_RejectsWithoutCallingClient()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnChmod(new ChmodFrame(
            "chmod",
            Id: 21,
            SessionId: "session-1",
            Path: "/scripts",
            File: "../escaped.sh",
            Perms: "0755"));

        Assert.Empty(client.PermissionChanges);
        AssertFailedResult(host, id: 21, "Invalid remote name");
    }

    [Fact]
    public async Task Chmod_InvalidPermissions_RejectsWithoutCallingClient()
    {
        await using var host = new FakePipeHost();
        var client = new MutationClient();
        await using var worker = CreateWorker(host, client);

        worker.OnChmod(new ChmodFrame(
            "chmod",
            Id: 15,
            SessionId: "session-1",
            Path: "/scripts",
            File: "run.sh",
            Perms: "08bad"));

        Assert.Empty(client.PermissionChanges);
        var result = Assert.Single(host.SentFrames.OfType<ResultFrame>());
        Assert.Equal(15, result.Id);
        Assert.False(result.Success);
        Assert.Equal("Invalid permissions '08bad'", result.Error);
    }

    [Fact(Timeout = 10_000)]
    public async Task QueuedDelete_CancelFrameOvertakesBlockedControlQueue()
    {
        await using var host = new FakePipeHost();
        using var listEntered = new ManualResetEventSlim();
        using var releaseList = new ManualResetEventSlim();
        var client = new MutationClient
        {
            ListDirectoryAction = (_, ct) =>
            {
                listEntered.Set();
                releaseList.Wait(ct);
                return [];
            },
        };
        await using var worker = CreateWorker(host, client);
        await host.StartAsync();
        worker.Start();

        try
        {
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"list","id":90,"session_id":"session-1","path":"/"}"""));
            Assert.True(listEntered.Wait(TimeSpan.FromSeconds(3)),
                "The blocking list operation never entered the transfer client.");

            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"delete","id":16,"session_id":"session-1","path":"/logs","files":["must-not-delete.txt"]}"""));
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"cancel","id":16,"session_id":"session-1"}"""));
            host.FeedInbound(JsonDocument.Parse(
                """{"msg":"session_ack","session_id":"session-1"}"""));

            // The list is the only control operation that can dispatch while its
            // backend call is blocked. session_ack follows Cancel in the inbound
            // FIFO; reaching its third dispatch proves the Cancel handler returned
            // after storing the pre-cancel, not merely that its pre-dispatch counter
            // increment ran, before the control queue is released.
            await WaitForDispatchCountAsync(worker, expected: 3, TimeSpan.FromSeconds(3));
            Assert.Equal(3, worker._dispatchedFrameCount);

            releaseList.Set();
            var result = await host.WaitForSentFrameAsync<ResultFrame>(
                frame => frame.Id == 16,
                TimeSpan.FromSeconds(3),
                "cancelled delete result id=16");

            Assert.Empty(client.DeletedFiles);
            Assert.False(result.Success);
            Assert.Equal("Cancelled", result.Error);
        }
        finally
        {
            releaseList.Set();
            host.CompleteInbound();
        }
    }

    [Fact]
    public async Task Rename_TransportFailureSignalsReconnectAfterSingleBackendCall()
    {
        await using var host = new FakePipeHost();
        var transportError = new TimeoutException("rename transport timed out");
        var client = new MutationClient
        {
            RenameAction = (_, _) => throw transportError,
        };
        await using var worker = CreateWorker(host, client);
        var supervisor = new FakeSupervisor();
        worker._supervisor = supervisor;

        worker.OnRename(new RenameFrame(
            "rename",
            Id: 17,
            SessionId: "session-1",
            FromPath: "/logs",
            FromName: "old.txt",
            ToPath: "/archive",
            ToName: "new.txt"));

        Assert.Single(client.Renames);
        var result = Assert.Single(host.SentFrames.OfType<ResultFrame>());
        Assert.Equal(17, result.Id);
        Assert.False(result.Success);
        Assert.Equal("Connection lost - retrying", result.Error);
        Assert.Same(transportError, supervisor.LastFault);
        Assert.True(worker._reconnectRequested);
    }

    private static TransferWorker CreateWorker(FakePipeHost host, ITransferClient client) =>
        new(
            host,
            client,
            sessionId: "session-1",
            logTag: "mutation-contract-test",
            parentToken: CancellationToken.None);

    private static void AssertSuccessfulResult(FakePipeHost host, int id)
    {
        var result = Assert.Single(host.SentFrames.OfType<ResultFrame>());
        Assert.Equal(id, result.Id);
        Assert.True(result.Success);
        Assert.Null(result.Error);
    }

    private static void AssertFailedResult(FakePipeHost host, int id, string error)
    {
        var result = Assert.Single(host.SentFrames.OfType<ResultFrame>());
        Assert.Equal(id, result.Id);
        Assert.False(result.Success);
        Assert.Equal(error, result.Error);
    }

    private static async Task WaitForDispatchCountAsync(
        TransferWorker worker,
        int expected,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (worker._dispatchedFrameCount < expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        if (worker._dispatchedFrameCount < expected)
        {
            throw new TimeoutException(
                $"Expected {expected} dispatched frames within {timeout}, observed {worker._dispatchedFrameCount}.");
        }
    }

    private sealed class MutationClient : ITransferClient
    {
        public Func<string, CancellationToken, IReadOnlyList<TransferFileInfo>> ListDirectoryAction { get; set; }
            = (_, _) => [];
        public Action<string, string> RenameAction { get; set; } = (_, _) => { };
        public List<string> DeletedFiles { get; } = new();
        public List<string> DeletedDirectories { get; } = new();
        public List<(string FromPath, string ToPath)> Renames { get; } = new();
        public List<(string Path, short Mode)> PermissionChanges { get; } = new();

        public bool IsConnected => true;
        public void Connect() { }
        public void Disconnect() { }
        public IReadOnlyList<TransferFileInfo> ListDirectory(string path, CancellationToken ct) =>
            ListDirectoryAction(path, ct);
        public (long Size, DateTime LastWriteUtc)? GetFileInfo(string remotePath, CancellationToken ct) => null;
        public void DownloadFile(string remotePath, Stream stream, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void UploadFile(Stream stream, string remotePath, bool canOverride, long resumeFrom, Action<long> onProgress, CancellationToken ct) { }
        public void DeleteFile(string remotePath) => DeletedFiles.Add(remotePath);
        public void DeleteDirectory(string remotePath) => DeletedDirectories.Add(remotePath);
        public void CreateDirectory(string remotePath) { }
        public void EnsureDirectory(string remotePath) { }
        public void Rename(string fromFullPath, string toFullPath)
        {
            Renames.Add((fromFullPath, toFullPath));
            RenameAction(fromFullPath, toFullPath);
        }
        public void ChangePermissions(string remotePath, short octalMode) =>
            PermissionChanges.Add((remotePath, octalMode));
        public void Dispose() { }
    }
}

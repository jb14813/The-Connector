using System;
using System.IO;
using System.Threading;
using FluentFTP;
using FluentFTP.Exceptions;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

/// <summary>
/// Contract tests for the FluentFTP adapter's transfer outcomes and metadata mapping.
/// FluentFTP's DownloadStream returns bool and UploadStream returns FtpStatus;
/// FtpTransferClient previously discarded both, so a server-rejected RETR/STOR
/// would fall through to TransferWorker which then emitted TransferDoneFrame
/// with success=true. The fix captures the result and throws IOException on
/// any non-success outcome. Internal Func<> seams also let these tests validate
/// listing/stat translation without needing a real FTP server.
/// </summary>
public class FtpTransferClientResultValidationTests
{
    // Build a client with dummy credentials. We never call Connect(), so the
    // host/port/user/password values are inert — only the seam fields matter.
    private static FtpTransferClient NewClient() =>
        new FtpTransferClient("127.0.0.1", port: 21, user: "u", password: "p", logTag: "test");

    [Fact]
    public void ListDirectory_MapsEntriesAndSkipsDotDirectories()
    {
        using var client = NewClient();
        var fileModified = new DateTime(2026, 8, 13, 12, 34, 56, DateTimeKind.Utc);
        var directoryModified = new DateTime(2026, 8, 12, 8, 0, 0, DateTimeKind.Local);
        client._getListingFunc = path =>
        {
            Assert.Equal("/remote", path);
            return
            [
                new FtpListItem { Name = ".", Type = FtpObjectType.Directory },
                new FtpListItem { Name = "..", Type = FtpObjectType.Directory },
                new FtpListItem
                {
                    Name = "report.log",
                    Type = FtpObjectType.File,
                    Size = 41,
                    Modified = fileModified,
                    RawPermissions = "-rw-r-----",
                    RawOwner = "alice",
                    RawGroup = "ops"
                },
                new FtpListItem
                {
                    Name = "archive",
                    Type = FtpObjectType.Directory,
                    Size = 7,
                    Modified = directoryModified,
                    RawPermissions = string.Empty,
                    RawOwner = string.Empty,
                    RawGroup = "staff"
                }
            ];
        };

        var entries = client.ListDirectory("/remote", CancellationToken.None);

        Assert.Collection(
            entries,
            file =>
            {
                Assert.Equal("report.log", file.Name);
                Assert.Equal(41, file.Size);
                Assert.False(file.IsDirectory);
                Assert.Equal(fileModified, file.LastWriteTimeUtc);
                Assert.Equal("-rw-r-----", file.PermissionsText);
                Assert.Equal("alice ops", file.Owner);
            },
            directory =>
            {
                Assert.Equal("archive", directory.Name);
                Assert.Equal(7, directory.Size);
                Assert.True(directory.IsDirectory);
                Assert.Equal(directoryModified.ToUniversalTime(), directory.LastWriteTimeUtc);
                Assert.Null(directory.PermissionsText);
                Assert.Equal("staff", directory.Owner);
            });
    }

    [Fact]
    public void ListDirectory_PreCancelled_DoesNotEnterFtpBoundary()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        var seamCalled = false;
        client._getListingFunc = _ =>
        {
            seamCalled = true;
            return [];
        };
        cts.Cancel();

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.ListDirectory("/remote", cts.Token));

        Assert.False(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void GetFileInfo_MapsMetadataAndReturnsNullForMissingOrFtpFailure()
    {
        using var client = NewClient();
        var modified = new DateTime(2026, 8, 13, 9, 15, 0, DateTimeKind.Local);
        var calls = 0;
        client._getObjectInfoFunc = path =>
        {
            calls++;
            return path switch
            {
                "/present" => new FtpListItem { Size = 1234, Modified = modified },
                "/missing" => null,
                "/failed" => throw new FtpException("stat failed"),
                _ => throw new InvalidOperationException(path)
            };
        };

        var present = client.GetFileInfo("/present", CancellationToken.None);
        var missing = client.GetFileInfo("/missing", CancellationToken.None);
        var failed = client.GetFileInfo("/failed", CancellationToken.None);

        Assert.Equal((1234L, modified.ToUniversalTime()), present);
        Assert.Null(missing);
        Assert.Null(failed);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void GetFileInfo_PreCancelled_DoesNotEnterFtpBoundary()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        var seamCalled = false;
        client._getObjectInfoFunc = _ =>
        {
            seamCalled = true;
            return null;
        };
        cts.Cancel();

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.GetFileInfo("/remote/file", cts.Token));

        Assert.False(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    // ---------- DownloadFile ----------

    [Fact]
    public void DownloadFile_DownloadStreamReturnsFalse_ThrowsIOException()
    {
        // Build the client and replace the real FluentFTP call with a stub
        // that returns false — modeling a server-rejected RETR (permissions,
        // file vanished, etc.). Without the fix, DownloadFile would return
        // normally and the worker would announce success.
        using var client = NewClient();
        client._downloadStreamFunc = (_, _, _, _) => false;

        // The progress callback is plumbed through but never invoked since
        // the stub doesn't simulate any progress events. We pass a sink so
        // the lambda inside DownloadFile compiles cleanly.
        Action<long> noProgress = _ => { };

        var ex = Assert.Throws<IOException>(() => client.DownloadFile(
            remotePath: "/does/not/matter.bin",
            stream: new MemoryStream(),
            resumeFrom: 0,
            onProgress: noProgress,
            ct: CancellationToken.None));

        // The exception message must surface the failure shape so production
        // logs (NetLog.TrafficError) and the FZ progress UI can show the user
        // *why* the transfer didn't complete instead of a bare "did not
        // complete". The presence of "did not complete" pins the wording the
        // worker greps for in IpcSession's transfer-error path.
        Assert.Contains("did not complete", ex.Message);
    }

    [Fact]
    public void DownloadFile_DownloadStreamReturnsFalse_MessageIncludesRemotePath()
    {
        // Bug-debugging matters here — when a CCS-FTP transfer fails in the
        // field, the user sees the wrapped error message in the FZ window.
        // Without the remote path in the text, the field log is useless for
        // distinguishing "permission on /etc/hosts" from "/var/log/foo.txt".
        using var client = NewClient();
        client._downloadStreamFunc = (_, _, _, _) => false;

        const string remotePath = "/var/log/diagnostic_2026-04-25.tar.gz";
        var ex = Assert.Throws<IOException>(() => client.DownloadFile(
            remotePath: remotePath,
            stream: new MemoryStream(),
            resumeFrom: 1024,
            onProgress: _ => { },
            ct: CancellationToken.None));

        // Path appears verbatim in the exception so the field log is
        // immediately actionable. Single-quoted to match the format string
        // in the production code path.
        Assert.Contains(remotePath, ex.Message);
    }

    [Fact]
    public void DownloadFile_DownloadStreamReturnsTrue_ReturnsCleanly()
    {
        // The happy path: FluentFTP returned true, meaning the bytes hit the
        // wire end-to-end. DownloadFile must NOT throw — otherwise we'd flip
        // every successful transfer into a fake error.
        using var client = NewClient();
        client._downloadStreamFunc = (_, _, _, _) => true;

        // No exception expected. The Record.Exception pattern keeps the
        // assertion explicit instead of relying on test-runner default.
        var ex = Record.Exception(() => client.DownloadFile(
            remotePath: "/file.bin",
            stream: new MemoryStream(),
            resumeFrom: 0,
            onProgress: _ => { },
            ct: CancellationToken.None));

        Assert.Null(ex);
    }

    // ---------- UploadFile ----------

    [Fact]
    public void UploadFile_StatusFailed_ThrowsIOException()
    {
        // FtpStatus.Failed = server rejected the STOR (full disk, permission
        // denied, transient network blip). Pre-fix this would return cleanly
        // and the worker would announce success.
        using var client = NewClient();
        client._uploadStreamFunc = (_, _, _, _, _) => FtpStatus.Failed;

        var ex = Assert.Throws<IOException>(() => client.UploadFile(
            stream: new MemoryStream(new byte[] { 1, 2, 3 }),
            remotePath: "/upload/target.bin",
            canOverride: true,
            resumeFrom: 0,
            onProgress: _ => { },
            ct: CancellationToken.None));

        // Message must include both the status enum value (Failed) AND the
        // remote path. The status enum name distinguishes Failed-vs-Skipped
        // when triaging field reports.
        Assert.Contains("did not complete", ex.Message);
        Assert.Contains("Failed", ex.Message);
        Assert.Contains("/upload/target.bin", ex.Message);
    }

    [Fact]
    public void UploadFile_StatusSkipped_ThrowsIOException()
    {
        // FtpStatus.Skipped = FluentFTP's existence-check decided not to
        // upload. The worker has its own file_exists prompt upstream; a
        // Rename answer intentionally reaches this canOverride=false path so
        // an existing file at the chosen name is not overwritten. Surface
        // Skipped as an IOException rather than silently claiming success.
        using var client = NewClient();
        client._uploadStreamFunc = (_, _, _, _, _) => FtpStatus.Skipped;

        var ex = Assert.Throws<IOException>(() => client.UploadFile(
            stream: new MemoryStream(new byte[] { 1 }),
            remotePath: "/upload/skipped.bin",
            canOverride: false,
            resumeFrom: 0,
            onProgress: _ => { },
            ct: CancellationToken.None));

        Assert.Contains("did not complete", ex.Message);
        Assert.Contains("Skipped", ex.Message);
        Assert.Contains("/upload/skipped.bin", ex.Message);
    }

    [Fact]
    public void UploadFile_StatusSuccess_ReturnsCleanly()
    {
        // Happy path: FtpStatus.Success means the bytes are on the server.
        // UploadFile must NOT throw — otherwise every successful upload
        // would flip into a fake error.
        using var client = NewClient();
        client._uploadStreamFunc = (_, _, _, _, _) => FtpStatus.Success;

        var ex = Record.Exception(() => client.UploadFile(
            stream: new MemoryStream(new byte[] { 9, 9, 9 }),
            remotePath: "/upload/ok.bin",
            canOverride: true,
            resumeFrom: 0,
            onProgress: _ => { },
            ct: CancellationToken.None));

        Assert.Null(ex);
    }

    // ---------- CreateDirectory ----------

    [Fact]
    public void CreateDirectory_CreateDirectoryReturnsFalse_ThrowsIOException()
    {
        using var client = NewClient();
        bool? forceArg = null;
        client._createDirectoryFunc = (_, force) =>
        {
            forceArg = force;
            return false;
        };

        var ex = Assert.Throws<IOException>(() =>
            client.CreateDirectory("/upload/existing"));

        Assert.False(forceArg);
        Assert.Contains("FTP mkdir did not complete", ex.Message);
        Assert.Contains("/upload/existing", ex.Message);
    }

    [Fact]
    public void EnsureDirectory_CreateDirectoryReturnsFalse_DoesNotThrow()
    {
        using var client = NewClient();
        bool? forceArg = null;
        client._createDirectoryFunc = (_, force) =>
        {
            forceArg = force;
            return false;
        };

        var ex = Record.Exception(() =>
            client.EnsureDirectory("/upload/existing"));

        Assert.Null(ex);
        Assert.True(forceArg);
    }

    [Fact]
    public void DownloadFile_ForwardsArgumentsAndReportsTransferredBytes()
    {
        using var client = NewClient();
        using var stream = new MemoryStream();
        Stream? capturedStream = null;
        string? capturedPath = null;
        long? capturedResume = null;
        long? reportedBytes = null;
        client._downloadStreamFunc = (actualStream, remotePath, resumeFrom, progress) =>
        {
            capturedStream = actualStream;
            capturedPath = remotePath;
            capturedResume = resumeFrom;
            progress!(new FtpProgress(0, 1) { TransferredBytes = 37 });
            return true;
        };

        client.DownloadFile(
            "/remote/source.bin", stream, resumeFrom: 12,
            onProgress: bytes => reportedBytes = bytes,
            ct: CancellationToken.None);

        Assert.Same(stream, capturedStream);
        Assert.Equal("/remote/source.bin", capturedPath);
        Assert.Equal(12, capturedResume);
        Assert.Equal(37, reportedBytes);
    }

    [Theory]
    [InlineData(0, true, FtpRemoteExists.Overwrite, 37)]
    [InlineData(0, false, FtpRemoteExists.Skip, 37)]
    [InlineData(12, false, FtpRemoteExists.Resume, 49)]
    public void UploadFile_ForwardsArgumentsModeAndResumeAdjustedProgress(
        long resumeFrom,
        bool canOverride,
        FtpRemoteExists expectedExists,
        long expectedReportedBytes)
    {
        using var client = NewClient();
        using var stream = new MemoryStream([1, 2, 3]);
        Stream? capturedStream = null;
        string? capturedPath = null;
        FtpRemoteExists? capturedExists = null;
        bool? capturedCreateDirectory = null;
        long? reportedBytes = null;
        client._uploadStreamFunc = (actualStream, remotePath, exists, createDirectory, progress) =>
        {
            capturedStream = actualStream;
            capturedPath = remotePath;
            capturedExists = exists;
            capturedCreateDirectory = createDirectory;
            progress!(new FtpProgress(0, 1) { TransferredBytes = 37 });
            return FtpStatus.Success;
        };

        client.UploadFile(
            stream, "/remote/target.bin", canOverride, resumeFrom,
            onProgress: bytes => reportedBytes = bytes,
            ct: CancellationToken.None);

        Assert.Same(stream, capturedStream);
        Assert.Equal("/remote/target.bin", capturedPath);
        Assert.Equal(expectedExists, capturedExists);
        Assert.False(capturedCreateDirectory);
        Assert.Equal(expectedReportedBytes, reportedBytes);
    }

    [Fact]
    public void DownloadFile_PreCancelledProgress_ThrowsOperationCancelled()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream();
        bool seamCalled = false;
        client._downloadStreamFunc = (_, _, _, progress) =>
        {
            seamCalled = true;
            cts.Cancel();
            progress!(new FtpProgress(0, 1) { TransferredBytes = 1 });
            return true;
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile(
                "/remote/source.bin", stream, 0, _ => { }, cts.Token));

        Assert.True(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void DownloadFile_PreCancelled_DoesNotEnterFtpBoundary()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream();
        bool seamCalled = false;
        client._downloadStreamFunc = (_, _, _, _) =>
        {
            seamCalled = true;
            return true;
        };
        cts.Cancel();

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile(
                "/remote/source.bin", stream, 0, _ => { }, cts.Token));

        Assert.False(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void DownloadFile_DirectCompletionAfterCancellation_ThrowsExactToken()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream();
        bool seamCalled = false;
        client._downloadStreamFunc = (_, _, _, _) =>
        {
            seamCalled = true;
            cts.Cancel();
            return true;
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile(
                "/remote/source.bin", stream, 0, _ => { }, cts.Token));

        Assert.True(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void UploadFile_PreCancelledProgress_ThrowsOperationCancelled()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream([1]);
        bool seamCalled = false;
        client._uploadStreamFunc = (_, _, _, _, progress) =>
        {
            seamCalled = true;
            cts.Cancel();
            progress!(new FtpProgress(0, 1) { TransferredBytes = 1 });
            return FtpStatus.Success;
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(
                stream, "/remote/target.bin", true, 0, _ => { }, cts.Token));

        Assert.True(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void UploadFile_PreCancelled_DoesNotEnterFtpBoundary()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream([1]);
        bool seamCalled = false;
        client._uploadStreamFunc = (_, _, _, _, _) =>
        {
            seamCalled = true;
            return FtpStatus.Success;
        };
        cts.Cancel();

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(
                stream, "/remote/target.bin", true, 0, _ => { }, cts.Token));

        Assert.False(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void UploadFile_DirectCompletionAfterCancellation_ThrowsExactToken()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream([1]);
        bool seamCalled = false;
        client._uploadStreamFunc = (_, _, _, _, _) =>
        {
            seamCalled = true;
            cts.Cancel();
            return FtpStatus.Success;
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(
                stream, "/remote/target.bin", true, 0, _ => { }, cts.Token));

        Assert.True(seamCalled);
        Assert.Equal(cts.Token, error.CancellationToken);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using TheConnectorApp.Modules.Ipc;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public class SftpTransferClientTests
{
    [Fact]
    public void Dispose_ReleasesConnectionAuthenticationMethods()
    {
        var client = new SftpTransferClient("127.0.0.1", 22, "alice", "pw");
        AuthenticationMethod[] methods = [];
        try
        {
            var innerClient = Assert.IsType<SftpClient>(
                typeof(SftpTransferClient)
                    .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(client));
            methods = innerClient.ConnectionInfo.AuthenticationMethods.ToArray();
            Assert.Equal(2, methods.Length);

            client.Dispose();

            Assert.All(methods, method =>
            {
                var disposedField = method.GetType().GetField(
                    "_isDisposed",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(disposedField);
                Assert.True(Assert.IsType<bool>(disposedField!.GetValue(method)));
            });
        }
        finally
        {
            client.Dispose();
            foreach (var method in methods) method.Dispose();
        }
    }

    // Root-cause regression guard: Renci's new SftpClient(host,port,user,password)
    // shortcut wires up ONLY PasswordAuthenticationMethod. That fails against
    // servers like the CCS device (10.0.0.11:22, OpenSSH 6.7) that advertise
    // only publickey,keyboard-interactive. The owned connection info MUST carry both
    // password and keyboard-interactive so either server config works.
    [Fact]
    public void CreateConnectionInfoOwner_Advertises_Password_And_KeyboardInteractive()
    {
        using var owner = SftpTransferClient.CreateConnectionInfoOwner(
            host: "127.0.0.1", port: 22, user: "alice", password: "pw");
        var info = owner.ConnectionInfo;

        Assert.Contains(info.AuthenticationMethods,
            m => m is PasswordAuthenticationMethod);
        Assert.Contains(info.AuthenticationMethods,
            m => m is KeyboardInteractiveAuthenticationMethod);
    }

    // The keyboard-interactive method is useless without a prompt handler —
    // Renci would deliver the server's prompt to nobody and the auth would
    // time out. Verify a handler is wired AND it answers prompts with the
    // password we were constructed with.
    [Fact]
    public void CreateConnectionInfoOwner_KeyboardInteractive_AnswersPromptsWithPassword()
    {
        const string password = "hunter2-correct-horse";
        using var owner = SftpTransferClient.CreateConnectionInfoOwner(
            host: "127.0.0.1", port: 22, user: "alice", password: password);
        var info = owner.ConnectionInfo;

        var ki = info.AuthenticationMethods
            .OfType<KeyboardInteractiveAuthenticationMethod>()
            .Single();

        var prompts = new[]
        {
            new AuthenticationPrompt(0, isEchoed: false, request: "Password:"),
            new AuthenticationPrompt(1, isEchoed: false, request: "Verification code:"),
        };
        var args = new AuthenticationPromptEventArgs(
            "alice", instruction: "", language: "en-US", prompts: prompts);

        // The C# event's backing field is private. Reach it by reflection
        // so we can invoke every subscribed handler and observe the effect.
        var field = typeof(KeyboardInteractiveAuthenticationMethod)
            .GetField("AuthenticationPrompt",
                BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var handler = field!.GetValue(ki) as System.EventHandler<AuthenticationPromptEventArgs>;
        Assert.NotNull(handler);
        handler!(ki, args);

        // Our handler must answer every prompt with the password so servers
        // that ask for just "Password:" and servers that add an instruction
        // prompt both succeed without user interaction.
        Assert.All(args.Prompts, p => Assert.Equal(password, p.Response));
    }

    // FillPromptsWithPassword is the static helper the KI subscription calls.
    // Testing it directly protects the logic if the event wiring in
    // connection-info construction is ever refactored.
    [Fact]
    public void FillPromptsWithPassword_SetsResponseOnEveryPrompt()
    {
        var prompts = new[]
        {
            new AuthenticationPrompt(0, isEchoed: false, request: "one"),
            new AuthenticationPrompt(1, isEchoed: false, request: "two"),
            new AuthenticationPrompt(2, isEchoed: true,  request: "three"),
        };
        var args = new AuthenticationPromptEventArgs(
            "alice", "", "en-US", prompts);

        SftpTransferClient.FillPromptsWithPassword(args, "secret");

        Assert.All(args.Prompts, p => Assert.Equal("secret", p.Response));
    }

    [Fact]
    public void Constructor_AllowsHostKeyVerifierDependency()
    {
        var identity = SshHostKeyIdentity.ForEndpoint("127.0.0.1", 22, "test");
        var verifier = new SshHostKeyVerifier(
            new SshKnownHostsStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "_known_hosts"), sshKeygenPath: null),
            _ => SshHostKeyPromptDecision.Reject);

        using var client = new SftpTransferClient("127.0.0.1", 22, "alice", "pw", verifier, identity);

        Assert.False(client.IsConnected);
    }

    [Fact]
    public void CreateExactDirectoryCore_BareExistsSshException_ThrowsIOException()
    {
        var fakeSftp = new FakeSftpBackend
        {
            OnCreateDirectory = _ => throw new SshException("Directory already exists"),
        };

        var ex = Assert.Throws<IOException>(() =>
            SftpTransferClient.CreateExactDirectoryCore(fakeSftp, "/logs/existing"));

        Assert.Contains("SFTP mkdir did not complete", ex.Message);
        Assert.Contains("/logs/existing", ex.Message);
        Assert.IsType<SshException>(ex.InnerException);
        Assert.False(TransferWorker.IsTransportFailure(ex));
    }

    [Fact]
    public void ListDirectory_MapsMetadataPermissionsAndSkipsDotEntries()
    {
        using var client = NewClient();
        var directoryTime = new DateTime(2026, 8, 14, 10, 11, 12, DateTimeKind.Utc);
        var linkTime = directoryTime.AddMinutes(1);
        var fileTime = directoryTime.AddMinutes(2);
        client._listDirectoryFunc = path =>
        {
            Assert.Equal("/remote", path);
            return
            [
                new FakeSftpFile { Name = "." },
                new FakeSftpFile { Name = ".." },
                new FakeSftpFile
                {
                    Name = "folder", IsDirectory = true, LastWriteTimeUtc = directoryTime,
                    UserId = 1001, GroupId = 1002,
                    OwnerCanRead = true, OwnerCanWrite = true, OwnerCanExecute = true,
                    GroupCanRead = true, GroupCanExecute = true,
                },
                new FakeSftpFile
                {
                    Name = "shortcut", IsSymbolicLink = true, Length = 17,
                    LastWriteTimeUtc = linkTime, UserId = 2001, GroupId = 2002,
                    OwnerCanRead = true, OwnerCanWrite = true, OwnerCanExecute = true,
                    GroupCanRead = true, GroupCanWrite = true, GroupCanExecute = true,
                    OthersCanRead = true, OthersCanWrite = true, OthersCanExecute = true,
                },
                new FakeSftpFile
                {
                    Name = "report.txt", Length = 4096, LastWriteTimeUtc = fileTime,
                    UserId = 3001, GroupId = 3002,
                    OwnerCanRead = true, OwnerCanWrite = true, GroupCanRead = true,
                },
            ];
        };

        var entries = client.ListDirectory("/remote", CancellationToken.None);

        Assert.Collection(
            entries,
            entry => Assert.Equal(
                new TransferFileInfo("folder", 0, true, directoryTime, "drwxr-x---", "1001 1002"),
                entry),
            entry => Assert.Equal(
                new TransferFileInfo("shortcut", 17, false, linkTime, "lrwxrwxrwx", "2001 2002"),
                entry),
            entry => Assert.Equal(
                new TransferFileInfo("report.txt", 4096, false, fileTime, "-rw-r-----", "3001 3002"),
                entry));
    }

    [Fact]
    public void ListDirectory_PreCancelled_DoesNotEnterSftpBoundary()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool seamCalled = false;
        client._listDirectoryFunc = _ =>
        {
            seamCalled = true;
            return [];
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.ListDirectory("/remote", cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(seamCalled);
    }

    [Fact]
    public void ListDirectory_DirectCompletionAfterCancellation_ThrowsExactToken()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        client._listDirectoryFunc = _ =>
        {
            cts.Cancel();
            return [];
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.ListDirectory("/remote", cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void ListDirectory_CancelledBetweenEntries_ThrowsExactToken()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        client._listDirectoryFunc = _ => Enumerate();

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.ListDirectory("/remote", cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);

        IEnumerable<ISftpFile> Enumerate()
        {
            yield return new FakeSftpFile { Name = "first" };
            cts.Cancel();
            yield return new FakeSftpFile { Name = "second" };
        }
    }

    [Fact]
    public void DownloadFile_DirectCompletionAfterCancellation_ThrowsExactToken()
    {
        using var client = NewClient();
        using var stream = new MemoryStream();
        using var cts = new CancellationTokenSource();
        bool progressReported = false;
        client._downloadFileAction = (path, output, progress) =>
        {
            Assert.Equal("/remote/source.bin", path);
            Assert.Same(stream, output);
            cts.Cancel();
            progress!(37);
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile(
                "/remote/source.bin", stream, resumeFrom: 0,
                _ => progressReported = true, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(progressReported);
    }

    [Fact]
    public void DownloadFile_PreCancelled_DoesNotEnterSftpBoundary()
    {
        using var client = NewClient();
        using var stream = new MemoryStream();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool seamCalled = false;
        client._downloadFileAction = (_, _, _) => seamCalled = true;

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile("/remote/source.bin", stream, 0, _ => { }, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(seamCalled);
    }

    [Fact]
    public void DownloadFile_DirectForwardsArgumentsAndReportsTransferredBytes()
    {
        using var client = NewClient();
        using var stream = new MemoryStream();
        long? reported = null;
        client._downloadFileAction = (path, output, progress) =>
        {
            Assert.Equal("/remote/source.bin", path);
            Assert.Same(stream, output);
            progress!(37);
        };

        client.DownloadFile(
            "/remote/source.bin", stream, resumeFrom: 0,
            bytes => reported = bytes, CancellationToken.None);

        Assert.Equal(37, reported);
    }

    [Fact]
    public void UploadFile_DirectCompletionAfterCancellation_ThrowsExactToken()
    {
        using var client = NewClient();
        using var stream = new MemoryStream([1, 2, 3]);
        using var cts = new CancellationTokenSource();
        bool progressReported = false;
        client._uploadFileAction = (input, path, canOverride, progress) =>
        {
            Assert.Same(stream, input);
            Assert.Equal("/remote/target.bin", path);
            Assert.True(canOverride);
            cts.Cancel();
            progress!(37);
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(
                stream, "/remote/target.bin", canOverride: true, resumeFrom: 0,
                _ => progressReported = true, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(progressReported);
    }

    [Fact]
    public void UploadFile_PreCancelled_DoesNotEnterSftpBoundary()
    {
        using var client = NewClient();
        using var stream = new MemoryStream([1]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool seamCalled = false;
        client._uploadFileAction = (_, _, _, _) => seamCalled = true;

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(stream, "/remote/target.bin", true, 0, _ => { }, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(seamCalled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UploadFile_DirectForwardsArgumentsAndReportsTransferredBytes(
        bool canOverride)
    {
        using var client = NewClient();
        using var stream = new MemoryStream([1, 2, 3]);
        long? reported = null;
        client._uploadFileAction = (input, path, actualCanOverride, progress) =>
        {
            Assert.Same(stream, input);
            Assert.Equal("/remote/target.bin", path);
            Assert.Equal(canOverride, actualCanOverride);
            progress!(41);
        };

        client.UploadFile(
            stream, "/remote/target.bin", canOverride, resumeFrom: 0,
            bytes => reported = bytes, CancellationToken.None);

        Assert.Equal(41, reported);
    }

    [Fact]
    public void DownloadFile_ResumeReadsFromOffsetAndReportsCopiedBytes()
    {
        using var client = NewClient();
        using var remote = new MemoryStream([1, 2, 3, 4, 5]);
        using var output = new MemoryStream();
        output.Write([1, 2]);
        string? openedPath = null;
        long? reported = null;
        client._openReadFunc = path =>
        {
            openedPath = path;
            return remote;
        };

        client.DownloadFile(
            "/remote/source.bin", output, resumeFrom: 2,
            bytes => reported = bytes, CancellationToken.None);

        Assert.Equal("/remote/source.bin", openedPath);
        Assert.Equal([1, 2, 3, 4, 5], output.ToArray());
        Assert.Equal(3, reported);
    }

    [Fact]
    public void DownloadFile_ResumeCancellationBeforeRead_ThrowsExactToken()
    {
        using var client = NewClient();
        using var remote = new MemoryStream([1, 2, 3]);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        client._openReadFunc = _ =>
        {
            cts.Cancel();
            return remote;
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile(
                "/remote/source.bin", output, resumeFrom: 1,
                _ => { }, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public void DownloadFile_ResumeCancellationAtEof_ThrowsExactToken()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var remote = new CancelOnEofReadStream([1, 2], cts);
        using var output = new MemoryStream();
        client._openReadFunc = _ => remote;

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.DownloadFile(
                "/remote/source.bin", output, resumeFrom: 1,
                _ => { }, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal([2], output.ToArray());
    }

    [Fact]
    public void UploadFile_ResumeTruncatesRemoteGrowthBeforeWritingRemainder()
    {
        using var client = NewClient();
        using var input = new MemoryStream([1, 2, 3, 4, 5]);
        input.Position = 2;
        using var remote = new MemoryStream([1, 2, 9, 9, 9, 9]);
        string? openedPath = null;
        FileMode? openedMode = null;
        FileAccess? openedAccess = null;
        long? reported = null;
        client._openWriteFunc = (path, mode, access) =>
        {
            openedPath = path;
            openedMode = mode;
            openedAccess = access;
            return remote;
        };

        client.UploadFile(
            input, "/remote/target.bin", canOverride: false, resumeFrom: 2,
            bytes => reported = bytes, CancellationToken.None);

        Assert.Equal("/remote/target.bin", openedPath);
        Assert.Equal(FileMode.OpenOrCreate, openedMode);
        Assert.Equal(FileAccess.Write, openedAccess);
        Assert.Equal([1, 2, 3, 4, 5], remote.ToArray());
        Assert.Equal(5, reported);
    }

    [Fact]
    public void UploadFile_ResumeRejectsRemoteShorterThanNegotiatedOffset()
    {
        using var client = NewClient();
        using var input = new MemoryStream([1, 2, 3]);
        input.Position = 2;
        using var remote = new MemoryStream();
        remote.WriteByte(1);
        remote.Position = 0;
        client._openWriteFunc = (_, _, _) => remote;

        var error = Assert.Throws<IOException>(() =>
            client.UploadFile(
                input, "/remote/shrank.bin", canOverride: false, resumeFrom: 2,
                _ => { }, CancellationToken.None));

        Assert.Contains("/remote/shrank.bin", error.Message);
        Assert.Contains("shorter", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1], remote.ToArray());
    }

    [Fact]
    public void UploadFile_ResumeCancellationBeforeRead_ThrowsExactToken()
    {
        using var client = NewClient();
        using var input = new MemoryStream([1, 2, 3]);
        input.Position = 1;
        using var remote = new MemoryStream([1]);
        using var cts = new CancellationTokenSource();
        client._openWriteFunc = (_, _, _) =>
        {
            cts.Cancel();
            return remote;
        };

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(
                input, "/remote/target.bin", canOverride: false, resumeFrom: 1,
                _ => { }, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal([1], remote.ToArray());
    }

    [Fact]
    public void UploadFile_ResumeCancellationAtEof_ThrowsExactToken()
    {
        using var client = NewClient();
        using var cts = new CancellationTokenSource();
        using var input = new CancelOnEofReadStream([1, 2], cts);
        input.Position = 1;
        using var remote = new MemoryStream();
        remote.WriteByte(1);
        remote.Position = 0;
        client._openWriteFunc = (_, _, _) => remote;

        var error = Assert.Throws<OperationCanceledException>(() =>
            client.UploadFile(
                input, "/remote/target.bin", canOverride: false, resumeFrom: 1,
                _ => { }, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal([1, 2], remote.ToArray());
    }

    private sealed class CancelOnEofReadStream : MemoryStream
    {
        private readonly CancellationTokenSource _cts;

        public CancelOnEofReadStream(byte[] buffer, CancellationTokenSource cts)
            : base(buffer)
        {
            _cts = cts;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var bytesRead = base.Read(buffer, offset, count);
            if (bytesRead == 0) _cts.Cancel();
            return bytesRead;
        }
    }

    private sealed class FakeSftpFile : ISftpFile
    {
        public SftpFileAttributes Attributes => null!;
        public string FullName { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public DateTime LastAccessTime { get; set; }
        public DateTime LastWriteTime { get; set; }
        public DateTime LastAccessTimeUtc { get; set; }
        public DateTime LastWriteTimeUtc { get; set; }
        public long Length { get; set; }
        public int UserId { get; set; }
        public int GroupId { get; set; }
        public bool IsSocket { get; set; }
        public bool IsSymbolicLink { get; set; }
        public bool IsRegularFile { get; set; }
        public bool IsBlockDevice { get; set; }
        public bool IsDirectory { get; set; }
        public bool IsCharacterDevice { get; set; }
        public bool IsNamedPipe { get; set; }
        public bool OwnerCanRead { get; set; }
        public bool OwnerCanWrite { get; set; }
        public bool OwnerCanExecute { get; set; }
        public bool GroupCanRead { get; set; }
        public bool GroupCanWrite { get; set; }
        public bool GroupCanExecute { get; set; }
        public bool OthersCanRead { get; set; }
        public bool OthersCanWrite { get; set; }
        public bool OthersCanExecute { get; set; }

        public void SetPermissions(short mode) => throw new NotSupportedException();
        public void Delete() => throw new NotSupportedException();
        public Task DeleteAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public void MoveTo(string destFileName) => throw new NotSupportedException();
        public void UpdateStatus() => throw new NotSupportedException();
    }

    private static SftpTransferClient NewClient() =>
        new("127.0.0.1", 22, "alice", "pw");
}

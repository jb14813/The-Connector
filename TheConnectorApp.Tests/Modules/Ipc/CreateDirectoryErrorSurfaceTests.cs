using System;
using Renci.SshNet.Common;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

// Regression guard for the v6.5.0 step 13 fix: previous CreateDirectory body
// caught EVERY SshException and treated it as "directory already exists",
// silently swallowing permission-denied, file-blocks-path, transport faults,
// and disk-full. Failed uploads then surfaced as confusing "no such directory"
// errors downstream. Three tests cover the three failure shapes the new code
// must distinguish: (1) real errors propagate, (2) benign exists-races
// swallow, (3) a file blocking the path rethrows so the caller sees the
// real failure rather than a phantom success.
public class CreateDirectoryErrorSurfaceTests
{
    // Permission-denied is NOT exists-shaped, so the catch's `when` filter
    // won't match and the exception must propagate untouched. The old code's
    // bare `catch (SshException) { }` swallowed this — the regression we
    // are guarding against.
    [Fact]
    public void PermissionDenied_Propagates()
    {
        var fakeSftp = new FakeSftpBackend
        {
            // CreateDirectory always throws permission-denied on every segment.
            OnCreateDirectory = _ => throw new SftpPermissionDeniedException("access denied"),
            // GetAttributes returns "not found" so the fast-path doesn't skip
            // the mkdir call and we actually exercise the throw path.
            OnGetAttributes = _ => throw new SftpPathNotFoundException(),
        };

        // The exception escapes CreateDirectoryCore as the original type with
        // the original message — caller sees the real failure.
        var ex = Assert.Throws<SftpPermissionDeniedException>(() =>
            CreateDirectoryTestShim.Call(fakeSftp, "/protected/newdir"));
        Assert.Contains("access denied", ex.Message);
    }

    // Stateful fake: GetAttributes returns not-found initially (so the
    // fast-path DirectoryExists check returns false and we DO call mkdir),
    // mkdir throws "File exists" (simulating FZ winning the race and
    // creating it while we were en route), and GetAttributes then returns
    // IsDirectory=true (confirming the race-creator was benign, not a
    // regular file blocking the path). The implementation must swallow.
    [Fact]
    public void BenignExistsRace_SwallowedWhenPathIsDirectory()
    {
        // Counters let the test assert the implementation actually attempted
        // mkdir AND ran the post-error verification (rather than skipping
        // either step and accidentally passing for the wrong reason).
        int createCalls = 0;
        int getAttrCalls = 0;
        var fakeSftp = new FakeSftpBackend
        {
            OnCreateDirectory = _ =>
            {
                createCalls++;
                // SshException is the parent type Renci surfaces for "exists";
                // the real client throws SftpPathExistsException or similar
                // but the LooksLikeExistsRace filter only inspects Message.
                throw new SshException("File exists");
            },
            OnGetAttributes = _ =>
            {
                getAttrCalls++;
                // Call 1: pre-mkdir exists-check → not found, so we proceed.
                // Call 2: post-"File exists" verification → actually a directory.
                if (getAttrCalls == 1) throw new SftpPathNotFoundException();
                return new FakeSftpFileAttributes { IsDirectory = true };
            },
        };

        // Should not throw — post-exception verifier confirms it IS a directory.
        CreateDirectoryTestShim.Call(fakeSftp, "/parent/child");

        // Two segments would mean two mkdir attempts, but parent's exists-check
        // on the SECOND segment won't reach mkdir if the fake returns directory
        // for everything after the first call. We only assert createCalls >= 1
        // for the leaf (and no throw) — the spec checks createCalls == 1
        // expecting the parent segment to be skipped via the fast-path. That
        // works here because after getAttrCalls > 1 the fake returns IsDirectory,
        // so the parent's pre-check skips mkdir and only the leaf hits the
        // exists-race path.
        Assert.Equal(1, createCalls);     // mkdir was actually attempted
        Assert.True(getAttrCalls >= 2);   // exists-check + post-race verify
    }

    // Same fake shape as BenignExistsRace, but the post-exception verifier
    // returns IsDirectory=false: a regular FILE is sitting at the path,
    // blocking the directory we wanted to create. The implementation must
    // rethrow the original SshException instead of pretending success — if
    // it swallowed, the next upload op would fail with a confusing
    // "no such directory" error rather than the real "File exists" cause.
    [Fact]
    public void FileBlocksPath_ThrowsOriginalException()
    {
        int getAttrCalls = 0;
        var fakeSftp = new FakeSftpBackend
        {
            OnCreateDirectory = _ => throw new SshException("File exists"),
            OnGetAttributes = _ =>
            {
                getAttrCalls++;
                // Call 1: pre-mkdir exists-check → not found, so we proceed.
                // Call 2: post-exception verifier → NOT a directory (regular
                // file is blocking the path) → the implementation rethrows.
                if (getAttrCalls == 1) throw new SftpPathNotFoundException();
                return new FakeSftpFileAttributes { IsDirectory = false };
            },
        };

        var ex = Assert.Throws<SshException>(() =>
            CreateDirectoryTestShim.Call(fakeSftp, "/parent/file"));
        Assert.Contains("File exists", ex.Message);
    }
}

// Test fake implementing the production ISftpBackend abstraction. Two Func<>
// hooks let each test parameterise the CreateDirectory + GetAttributes
// behaviour without subclassing.
internal sealed class FakeSftpBackend : ISftpBackend
{
    // Action throws to simulate Renci's mkdir failure modes (permission
    // denied, exists-race, transport drop). Default: no-op success.
    public Action<string> OnCreateDirectory { get; set; } = _ => { };

    // Func returns the attributes record OR throws SftpPathNotFoundException
    // to simulate the "not found" shape Renci's GetAttributes uses. Default:
    // path-not-found so tests opt-in to existence by providing a hook.
    public Func<string, FakeSftpFileAttributes> OnGetAttributes { get; set; } =
        _ => throw new SftpPathNotFoundException();

    public void CreateDirectory(string path) => OnCreateDirectory(path);

    // Translates the fake's "throw to indicate not-found" convention into the
    // ISftpBackend contract's TryGetIsDirectory(out bool) shape — matches the
    // production RenciSftpBackend wrapper which catches SftpPathNotFoundException
    // and returns false.
    public bool TryGetIsDirectory(string path, out bool isDirectory)
    {
        try
        {
            isDirectory = OnGetAttributes(path).IsDirectory;
            return true;
        }
        catch (SftpPathNotFoundException)
        {
            isDirectory = false;
            return false;
        }
    }
}

// Stand-in for Renci's SftpFileAttributes — the production backend only
// reads .IsDirectory from the real type, so the fake only exposes that.
internal sealed class FakeSftpFileAttributes
{
    public bool IsDirectory { get; init; }
}

// Thin helper that bridges the test-side fake to the production-side static
// CreateDirectoryCore method. Lets tests stay readable without exposing the
// implementation type directly in every Assert.Throws call site.
internal static class CreateDirectoryTestShim
{
    public static void Call(ISftpBackend backend, string remotePath) =>
        SftpTransferClient.CreateDirectoryCore(backend, remotePath);
}

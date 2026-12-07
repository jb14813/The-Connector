using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("7.9.0.9", "7.9.1", true)]
    [InlineData("7.9.1", "7.9.1", false)]
    public void RunCheckCore_ThreePartReleaseUpdatesFourPartPreviewWithoutRepeating(
        string localVersion, string remoteVersion, bool shouldLaunch)
    {
        string? launchedPath = null;
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => Version.Parse(path == LocalExe ? localVersion : remoteVersion),
            launchProcess: path => launchedPath = path);

        Assert.Equal(shouldLaunch ? UpdateCheckOutcome.UpdateLaunched : UpdateCheckOutcome.UpToDate,
            result.Outcome);
        Assert.Equal(shouldLaunch ? RemoteInstaller : null, launchedPath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetVersionSafe_MissingPath_ReturnsNull(string? path)
    {
        Assert.Null(UpdateChecker.GetVersionSafe(path));
    }

    [Fact]
    public void GetVersionSafe_NonexistentFile_ReturnsNull()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(), $"tc-missing-version-{Guid.NewGuid():N}.exe");
        Assert.False(File.Exists(missingPath));

        Assert.Null(UpdateChecker.GetVersionSafe(missingPath));
    }

    [Fact]
    public void GetVersionSafe_FileWithoutVersionMetadata_ReturnsNull()
    {
        var tempPath = Path.Combine(
            Path.GetTempPath(), $"tc-no-version-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllText(tempPath, "not a versioned executable");

            Assert.Null(UpdateChecker.GetVersionSafe(tempPath));
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void GetVersionSafe_CurrentAssembly_ReturnsFileProductVersion()
    {
        var assemblyPath = typeof(UpdateChecker).Assembly.Location;
        var fileInfo = FileVersionInfo.GetVersionInfo(assemblyPath);
        var versionText = fileInfo.ProductVersion ?? fileInfo.FileVersion;
        Assert.True(Version.TryParse(versionText, out var expected));

        var actual = UpdateChecker.GetVersionSafe(assemblyPath);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void GetVersionSafe_RenamedPayload_PreservesAssemblyVersion()
    {
        var assemblyPath = typeof(UpdateChecker).Assembly.Location;
        var payload = Path.Combine(Path.GetTempPath(), $"tc-version-{Guid.NewGuid():N}.payload");
        try
        {
            File.Copy(assemblyPath, payload);
            var version = UpdateChecker.GetVersionSafe(payload);
            Assert.NotNull(version);
            Assert.Equal(UpdateChecker.GetVersionSafe(assemblyPath), version);
        }
        finally
        {
            File.Delete(payload);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\test", @"C:\Users\test", true)]
    [InlineData(@"C:\USERS\TEST", @"c:\users\test", true)]
    [InlineData(@"C:\Users\test\", @"C:\Users\test", true)]
    [InlineData(@"C:\Users\test", @"C:\Users\test\", true)]
    [InlineData(@"C:\Users\test\\", @"C:\Users\test", true)]
    [InlineData(@"C:/Users/test", @"C:\Users\test", true)]
    [InlineData(@"C:\Users\test", @"C:/Users/test", true)]
    [InlineData(@"C:/Users/test/", @"C:\Users\test\", true)]
    [InlineData(@"C:\Users\test", @"C:\Users\other", false)]
    [InlineData(@"C:\Users\test", @"C:\Users\test2", false)]
    [InlineData(@"C:\Users", @"C:\Users\test", false)]
    [InlineData(@"D:\Users\test", @"C:\Users\test", false)]
    public void IsSameDirectory_ComparesPaths_ReturnsExpectedResult(string pathA, string pathB, bool expected)
    {
        // Act
        var result = UpdateChecker.IsSameDirectory(pathA, pathB);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("", "C:\\Users\\test")]
    [InlineData("C:\\Users\\test", "")]
    [InlineData("", "")]
    public void IsSameDirectory_WithEmptyPaths_ReturnsFalse(string pathA, string pathB)
    {
        // Act
        var result = UpdateChecker.IsSameDirectory(pathA, pathB);

        // Assert
        Assert.False(result);
    }

    [Theory]
    [InlineData(null, "C:\\Users\\test")]
    [InlineData("C:\\Users\\test", null)]
    [InlineData(null, null)]
    public void IsSameDirectory_WithNullPaths_ReturnsFalse(string? pathA, string? pathB)
    {
        // Act
        var result = UpdateChecker.IsSameDirectory(pathA!, pathB!);

        // Assert
        Assert.False(result);
    }

    [Theory]
    [InlineData(":::invalid:::", "C:\\Users\\test")]
    [InlineData("C:\\Users\\test", ":::invalid:::")]
    [InlineData("<>|?*", "C:\\Users\\test")]
    public void IsSameDirectory_WithInvalidPaths_ReturnsFalse(string pathA, string pathB)
    {
        // Act
        var result = UpdateChecker.IsSameDirectory(pathA, pathB);

        // Assert
        Assert.False(result);
    }

    // ── Authenticode / signer-retry tests ────────────────────────

    [Fact]
    public void HasValidAuthenticodeSignature_NonPeFile_ReturnsFalse()
    {
        var tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmp, "not a PE file");
            Assert.False(UpdateChecker.HasValidAuthenticodeSignature(tmp));
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void HasValidAuthenticodeSignature_MissingFile_ReturnsFalse()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.exe");
        // WinVerifyTrust on a missing file returns non-zero — caught as non-throw false
        Assert.False(UpdateChecker.HasValidAuthenticodeSignature(missing));
    }

    [Fact]
    public void TryGetSignerSubject_NonPeFile_ReturnsFalseWithEmptySubject()
    {
        var tempPath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempPath, "not a signed PE file");

            var result = UpdateChecker.TryGetSignerSubject(tempPath, out var subject);

            Assert.False(result);
            Assert.Equal(string.Empty, subject);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void DefaultOpenReadLock_DeniesWriteAndDeleteUntilDisposed()
    {
        var tempRoot = Directory.CreateTempSubdirectory("tc-update-lock-");
        try
        {
            var installerPath = Path.Combine(tempRoot.FullName, "Installer.exe");
            File.WriteAllText(installerPath, "original");
            var options = new UpdateCheckerOptions();

            var guard = options.OpenReadLock(installerPath);
            Assert.NotNull(guard);
            try
            {
                Assert.Throws<IOException>(() =>
                {
                    using var writer = new FileStream(
                        installerPath,
                        FileMode.Open,
                        FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                });
                Assert.Throws<IOException>(() => File.Delete(installerPath));
                Assert.Equal("original", File.ReadAllText(installerPath));
            }
            finally
            {
                guard.Dispose();
            }

            File.WriteAllText(installerPath, "replacement");
            Assert.Equal("replacement", File.ReadAllText(installerPath));
            File.Delete(installerPath);
            Assert.False(File.Exists(installerPath));
            Assert.Null(options.OpenReadLock(installerPath));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    // ── RunCheckCore tests ─────────────────────────────────────

    private const string LocalExe = @"C:\app\TheConnector.exe";
    private const string RemoteRoot = @"\\share\path";
    private const string RemoteInstaller = @"\\share\path\Installer.exe";
    private const string RemotePayload = @"\\share\path\TheConnector\TheConnector.payload";

    [Fact]
    public void RunCheckCore_PayloadWithoutSharedExe_LaunchesTrustedInstaller()
    {
        string? launched = null;
        var result = InvokeCore(
            RemoteInstaller,
            fileExists: path => path == RemotePayload || path == RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(8, 0, 9) : new Version(8, 1, 0),
            launchProcess: path => launched = path);

        Assert.Equal(UpdateCheckOutcome.UpdateLaunched, result.Outcome);
        Assert.Equal(new Version(8, 1, 0), result.RemoteVersion);
        Assert.Equal(RemoteInstaller, launched);
    }

    private static UpdateCheckResult InvokeCore(
        string? installerPath,
        Func<string, bool>? fileExists = null,
        Func<string, Version?>? readVersion = null,
        Func<string, string, ExecutableTrustStatus>? evaluateTrust = null,
        Action<string>? launchProcess = null,
        Func<string, IDisposable?>? openReadLock = null,
        CancellationToken ct = default)
    {
        return UpdateChecker.RunCheckCore(
            installerPath,
            currentExePath: LocalExe,
            fileExists: fileExists ?? (_ => true),
            readVersion: readVersion ?? (_ => new Version(7, 1, 2)),
            evaluateTrust: evaluateTrust ?? ((_, _) => ExecutableTrustStatus.Trusted),
            launchProcess: launchProcess ?? (_ => { }),
            // Tests use fake paths, so never take a real file lock — a real
            // FileStream open on a bogus UNC could hang the test run.
            openReadLock: openReadLock ?? (_ => null),
            ct: ct);
    }

    [Fact]
    public void RunCheckCore_NullInstallerPath_ReturnsNotConfigured()
    {
        var result = InvokeCore(installerPath: null);
        Assert.Equal(UpdateCheckOutcome.NotConfigured, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_EmptyInstallerPath_ReturnsNotConfigured()
    {
        var result = InvokeCore(installerPath: "   ");
        Assert.Equal(UpdateCheckOutcome.NotConfigured, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_InstallerPathWithoutDirectory_ReturnsNotConfiguredBeforeDependencies()
    {
        var dependencyCalls = 0;

        var result = InvokeCore(
            installerPath: "Installer.exe",
            fileExists: _ =>
            {
                dependencyCalls++;
                return true;
            },
            readVersion: _ =>
            {
                dependencyCalls++;
                return new Version(7, 1, 2);
            },
            evaluateTrust: (_, _) =>
            {
                dependencyCalls++;
                return ExecutableTrustStatus.Trusted;
            },
            launchProcess: _ => dependencyCalls++,
            openReadLock: _ =>
            {
                dependencyCalls++;
                return null;
            });

        Assert.Equal(UpdateCheckOutcome.NotConfigured, result.Outcome);
        Assert.Equal(0, dependencyCalls);
    }

    [Fact]
    public void RunCheckCore_InstallerPathEqualsLocalDir_ReturnsNotConfigured()
    {
        // Self-update loop guard — remote root == local install dir.
        var localDirInstaller = Path.Combine(
            Path.GetDirectoryName(LocalExe)!, "Installer.exe");
        var result = InvokeCore(installerPath: localDirInstaller);
        Assert.Equal(UpdateCheckOutcome.NotConfigured, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_RemotePayloadMissing_ReturnsRemoteUnreachable()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            fileExists: path => path != RemotePayload);
        Assert.Equal(UpdateCheckOutcome.RemoteUnreachable, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_RemoteVersionUnreadable_ReturnsRemoteUnreachable()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == RemotePayload ? null : new Version(7, 1, 2));
        Assert.Equal(UpdateCheckOutcome.RemoteUnreachable, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_LocalVersionUnreadable_ReturnsRemoteUnreachable()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? null : new Version(7, 1, 3));
        Assert.Equal(UpdateCheckOutcome.RemoteUnreachable, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_UnexpectedVersionReaderFailure_ReturnsUnknownErrorWithoutLaunching()
    {
        string? readPath = null;
        var readCalls = 0;
        var launchCalls = 0;

        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path =>
            {
                readPath = path;
                readCalls++;
                throw new InvalidOperationException("version reader failed");
            },
            launchProcess: _ => launchCalls++);

        Assert.Equal(UpdateCheckOutcome.UnknownError, result.Outcome);
        Assert.Equal("version reader failed", result.Detail);
        Assert.Equal(RemotePayload, readPath);
        Assert.Equal(1, readCalls);
        Assert.Equal(0, launchCalls);
    }

    [Fact]
    public void RunCheckCore_RemoteEqualToLocal_ReturnsUpToDate()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: _ => new Version(7, 1, 2));
        Assert.Equal(UpdateCheckOutcome.UpToDate, result.Outcome);
        Assert.Equal(new Version(7, 1, 2), result.LocalVersion);
    }

    [Fact]
    public void RunCheckCore_RemoteOlderThanLocal_ReturnsUpToDate()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 5) : new Version(7, 1, 2));
        Assert.Equal(UpdateCheckOutcome.UpToDate, result.Outcome);
        Assert.Equal(new Version(7, 1, 5), result.LocalVersion);
    }

    [Fact]
    public void RunCheckCore_InstallerExeMissing_ReturnsInstallerMissing()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            fileExists: path => path == RemotePayload, // payload exists, installer does not
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3));
        Assert.Equal(UpdateCheckOutcome.InstallerMissing, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_TrustReportsMissing_ReturnsInstallerMissingWithoutLaunching()
    {
        var launchCalls = 0;
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => ExecutableTrustStatus.Missing,
            launchProcess: _ => launchCalls++);

        Assert.Equal(UpdateCheckOutcome.InstallerMissing, result.Outcome);
        Assert.Equal(0, launchCalls);
    }

    [Fact]
    public void RunCheckCore_ChildSignatureInvalid_ReturnsSignatureInvalid()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => ExecutableTrustStatus.ChildSignatureInvalid);
        Assert.Equal(UpdateCheckOutcome.SignatureInvalid, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_SignerMismatch_ReturnsSignerMismatch()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => ExecutableTrustStatus.SignerMismatch);
        Assert.Equal(UpdateCheckOutcome.SignerMismatch, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_CurrentApplicationUnsigned_CollapsesToSignerMismatch()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => ExecutableTrustStatus.CurrentApplicationUnsigned);
        Assert.Equal(UpdateCheckOutcome.SignerMismatch, result.Outcome);
    }

    [Fact]
    public void RunCheckCore_UnknownTrustStatus_ReturnsUnknownErrorWithoutLaunching()
    {
        var launchCalls = 0;
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => (ExecutableTrustStatus)int.MaxValue,
            launchProcess: _ => launchCalls++);

        Assert.Equal(UpdateCheckOutcome.UnknownError, result.Outcome);
        Assert.Equal(0, launchCalls);
    }

    [Fact]
    public void RunCheckCore_TrustEvalThrowsIOException_ReturnsRemoteUnreachable()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => throw new IOException("network share down"));
        Assert.Equal(UpdateCheckOutcome.RemoteUnreachable, result.Outcome);
        Assert.Contains("network share down", result.Detail);
    }

    [Fact]
    public void RunCheckCore_TrustEvalThrowsUnauthorized_ReturnsRemoteUnreachable()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) => throw new UnauthorizedAccessException("access denied"));
        Assert.Equal(UpdateCheckOutcome.RemoteUnreachable, result.Outcome);
        Assert.Contains("access denied", result.Detail);
    }

    [Fact]
    public void RunCheckCore_AllChecksPass_LaunchesInstallerAndReturnsUpdateLaunched()
    {
        string? launchedPath = null;
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            launchProcess: path => launchedPath = path);

        Assert.Equal(UpdateCheckOutcome.UpdateLaunched, result.Outcome);
        Assert.Equal(RemoteInstaller, launchedPath);
    }

    [Fact]
    public void RunCheckCore_HoldsInstallerGuardThroughTrustAndLaunch_ThenDisposesIt()
    {
        var guard = new TrackingDisposable();
        string? lockedPath = null;
        var trustObservedLiveGuard = false;
        var launchObservedLiveGuard = false;

        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            evaluateTrust: (_, _) =>
            {
                trustObservedLiveGuard = !guard.IsDisposed;
                return ExecutableTrustStatus.Trusted;
            },
            launchProcess: _ => launchObservedLiveGuard = !guard.IsDisposed,
            openReadLock: path =>
            {
                lockedPath = path;
                return guard;
            });

        Assert.Equal(UpdateCheckOutcome.UpdateLaunched, result.Outcome);
        Assert.Equal(RemoteInstaller, lockedPath);
        Assert.True(trustObservedLiveGuard);
        Assert.True(launchObservedLiveGuard);
        Assert.True(guard.IsDisposed);
        Assert.Equal(1, guard.DisposeCalls);
    }

    [Fact]
    public void RunCheckCore_InstallerMissing_DoesNotLaunchLegacyRootExecutable()
    {
        // An older root launcher cannot install the .payload distribution.
        var remoteConnectorExe = Path.Combine(RemoteRoot, "TheConnector.exe");
        string? launchedPath = null;

        var result = InvokeCore(
            installerPath: RemoteInstaller,
            fileExists: path => path == RemotePayload || path == remoteConnectorExe,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            launchProcess: path => launchedPath = path);

        Assert.Equal(UpdateCheckOutcome.InstallerMissing, result.Outcome);
        Assert.Null(launchedPath);
    }

    [Fact]
    public void RunCheckCore_LaunchThrows_ReturnsLaunchFailedWithDetail()
    {
        var result = InvokeCore(
            installerPath: RemoteInstaller,
            readVersion: path => path == LocalExe ? new Version(7, 1, 2) : new Version(7, 1, 3),
            launchProcess: _ => throw new InvalidOperationException("file locked"));

        Assert.Equal(UpdateCheckOutcome.LaunchFailed, result.Outcome);
        Assert.Equal("file locked", result.Detail);
    }

    // ── CheckForUpdateNowAsync tests ────────────────────────────

    private static UpdateChecker MakeCheckerWith(UpdateCheckerOptions options)
        => new UpdateChecker(options);

    [Fact]
    public async Task CheckForUpdateNowAsync_PropagatesCancellation()
    {
        var options = new UpdateCheckerOptions { CurrentExePath = () => LocalExe };
        var checker = MakeCheckerWith(options);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => checker.CheckForUpdateNowAsync(RemoteInstaller, cts.Token));
    }

    // ── Update outcome policies (2026-06-09 spec §§4.4-4.5) ─────────────

    // The process-local startup/retry reservation burns only after a result
    // that definitively finished the user-facing update decision. Path/setup,
    // transport, launch, and unexpected failures remain retryable.
    [Theory]
    [InlineData((int)UpdateCheckOutcome.UpToDate, true)]
    [InlineData((int)UpdateCheckOutcome.UpdateLaunched, true)]
    [InlineData((int)UpdateCheckOutcome.NotConfigured, false)]
    [InlineData((int)UpdateCheckOutcome.RemoteUnreachable, false)]
    [InlineData((int)UpdateCheckOutcome.InstallerMissing, false)]
    [InlineData((int)UpdateCheckOutcome.SignatureInvalid, true)]
    [InlineData((int)UpdateCheckOutcome.SignerMismatch, true)]
    [InlineData((int)UpdateCheckOutcome.LaunchFailed, false)]
    [InlineData((int)UpdateCheckOutcome.UnknownError, false)]
    [InlineData(int.MaxValue, false)]
    public void IsBurningOutcome_IsTotalOverEnumAndKeepsUnknownRetryable(
        int outcomeRaw,
        bool expected)
        => Assert.Equal(expected, UpdateChecker.IsBurningOutcome((UpdateCheckOutcome)outcomeRaw));

    // The date gate must be TOTAL over the enum: only RemoteUnreachable is
    // transient (retry same day); everything else stamps the date.
    // CS0051 note: UpdateCheckOutcome is internal — a public test method cannot
    // expose it in its signature (InternalsVisibleTo grants visibility, not
    // accessibility widening). House pattern (AppCoordinatorTests): pass ints,
    // cast in the body. (int)Enum.Member in InlineData is a legal constant.
    [Theory]
    [InlineData((int)UpdateCheckOutcome.UpToDate, true)]
    [InlineData((int)UpdateCheckOutcome.UpdateLaunched, true)]
    [InlineData((int)UpdateCheckOutcome.NotConfigured, true)]
    [InlineData((int)UpdateCheckOutcome.RemoteUnreachable, false)]
    [InlineData((int)UpdateCheckOutcome.InstallerMissing, true)]
    [InlineData((int)UpdateCheckOutcome.SignatureInvalid, true)]
    [InlineData((int)UpdateCheckOutcome.SignerMismatch, true)]
    [InlineData((int)UpdateCheckOutcome.LaunchFailed, true)]
    [InlineData((int)UpdateCheckOutcome.UnknownError, true)]
    [InlineData(int.MaxValue, true)]
    public void IsDefinitiveOutcome_IsTotalOverEnumAndRecordsUnknown(int outcomeRaw, bool expected)
        => Assert.Equal(expected, UpdateChecker.IsDefinitiveOutcome((UpdateCheckOutcome)outcomeRaw));

    private sealed class TrackingDisposable : IDisposable
    {
        public bool IsDisposed { get; private set; }
        public int DisposeCalls { get; private set; }

        public void Dispose()
        {
            DisposeCalls++;
            IsDisposed = true;
        }
    }
}

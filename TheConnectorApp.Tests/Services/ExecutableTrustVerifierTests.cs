using System;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class ExecutableTrustVerifierTests
{
    [Fact]
    public void EvaluateTrustedChildExecutable_MissingChild_ReturnsMissing()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: path => !path.EndsWith("fzconnector.exe", StringComparison.OrdinalIgnoreCase),
            readSigner: _ => new ExecutableSignerInfo(true, "CN=DEMO"));

        Assert.Equal(ExecutableTrustStatus.Missing, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_UnsignedCurrentApp_ReturnsCurrentApplicationUnsigned()
    {
        // The pure evaluator still classifies an unsigned host as
        // CurrentApplicationUnsigned. As of v7.1.16 EnsureTrustedAppChildExecutable
        // treats that status as fail-closed (throws) instead of skipping, so
        // unsigned local builds no longer launch sidecars unverified.
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: path => path.EndsWith("TheConnector.exe", StringComparison.OrdinalIgnoreCase)
                ? new ExecutableSignerInfo(false, null)
                : new ExecutableSignerInfo(true, "CN=DEMO"));

        Assert.Equal(ExecutableTrustStatus.CurrentApplicationUnsigned, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_InvalidChildSignature_ReturnsChildSignatureInvalid()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: path => path.EndsWith("TheConnector.exe", StringComparison.OrdinalIgnoreCase)
                ? new ExecutableSignerInfo(true, "CN=DEMO")
                : new ExecutableSignerInfo(false, null));

        Assert.Equal(ExecutableTrustStatus.ChildSignatureInvalid, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_DifferentSigner_ReturnsSignerMismatch()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: path => path.EndsWith("TheConnector.exe", StringComparison.OrdinalIgnoreCase)
                ? new ExecutableSignerInfo(true, "CN=DEMO")
                : new ExecutableSignerInfo(true, "CN=Unexpected"));

        Assert.Equal(ExecutableTrustStatus.SignerMismatch, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_SameSigner_ReturnsTrusted()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: _ => new ExecutableSignerInfo(true, "CN=DEMO"));

        Assert.Equal(ExecutableTrustStatus.Trusted, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_ValidCurrentSignatureWithoutSubject_FailsClosed()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: path => path.EndsWith("TheConnector.exe", StringComparison.OrdinalIgnoreCase)
                ? new ExecutableSignerInfo(true, "  ")
                : new ExecutableSignerInfo(true, "CN=DEMO"));

        Assert.Equal(ExecutableTrustStatus.CurrentApplicationUnsigned, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_ValidChildSignatureWithoutSubject_FailsClosed()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: path => path.EndsWith("TheConnector.exe", StringComparison.OrdinalIgnoreCase)
                ? new ExecutableSignerInfo(true, "CN=DEMO")
                : new ExecutableSignerInfo(true, null));

        Assert.Equal(ExecutableTrustStatus.ChildSignatureInvalid, status);
    }

    [Fact]
    public void EvaluateTrustedChildExecutable_SignerSubjectComparison_IsCaseInsensitive()
    {
        var status = ExecutableTrustVerifier.EvaluateTrustedChildExecutable(
            currentExePath: @"C:\App\TheConnector.exe",
            childExePath: @"C:\App\fzconnector\fzconnector.exe",
            fileExists: _ => true,
            readSigner: path => path.EndsWith("TheConnector.exe", StringComparison.OrdinalIgnoreCase)
                ? new ExecutableSignerInfo(true, "CN=DEMO")
                : new ExecutableSignerInfo(true, "CN=SamplePublisher"));

        Assert.Equal(ExecutableTrustStatus.Trusted, status);
    }

    [Fact]
    public void VerifyTrustedAppChildExecutable_RepeatedPath_RechecksChildSignature()
    {
        const string currentExePath = @"C:\App\TheConnector.exe";
        var childExePath = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-sidecar-cache-{Guid.NewGuid():N}.exe");
        var childSignatureValid = true;
        var childSignerReads = 0;

        ExecutableSignerInfo ReadSigner(string path)
        {
            if (string.Equals(path, currentExePath, StringComparison.OrdinalIgnoreCase))
                return new ExecutableSignerInfo(true, "CN=DEMO");

            childSignerReads++;
            return childSignatureValid
                ? new ExecutableSignerInfo(true, "CN=DEMO")
                : new ExecutableSignerInfo(false, null);
        }

        var first = ExecutableTrustVerifier.VerifyTrustedAppChildExecutable(
            childExePath,
            currentExePath,
            fileExists: _ => true,
            readSigner: ReadSigner);

        childSignatureValid = false;
        var second = ExecutableTrustVerifier.VerifyTrustedAppChildExecutable(
            childExePath,
            currentExePath,
            fileExists: _ => true,
            readSigner: ReadSigner);

        Assert.Equal(ExecutableTrustStatus.Trusted, first);
        Assert.Equal(ExecutableTrustStatus.ChildSignatureInvalid, second);
        Assert.Equal(2, childSignerReads);
    }

    [Fact]
    public void VerifyTrustedAppChildExecutable_MissingFile_ReturnsMissingBeforeSignerChecks()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-missing-sidecar-{Guid.NewGuid():N}.exe");

        var status = ExecutableTrustVerifier.VerifyTrustedAppChildExecutable(missingPath);

        Assert.Equal(ExecutableTrustStatus.Missing, status);
    }

    [Fact]
    public void EnsureTrustedAppChildExecutable_MissingFile_ThrowsNamedFileNotFound()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(),
            $"TheConnector-missing-sidecar-{Guid.NewGuid():N}.exe");

        var error = Assert.Throws<FileNotFoundException>(
            () => ExecutableTrustVerifier.EnsureTrustedAppChildExecutable(missingPath, "FZConnector"));

        Assert.Equal(missingPath, error.FileName);
        Assert.Equal($"FZConnector not found at: {missingPath}", error.Message);
    }

    [Theory]
    [InlineData(
        (int)ExecutableTrustStatus.CurrentApplicationUnsigned,
        "current app executable is unsigned")]
    [InlineData(
        (int)ExecutableTrustStatus.ChildSignatureInvalid,
        "child executable is unsigned or its signature is invalid")]
    [InlineData(
        (int)ExecutableTrustStatus.SignerMismatch,
        "child executable signer does not match the current app signer")]
    [InlineData(int.MaxValue, "2147483647")]
    public void DescribeFailure_MapsLiveRefusalStatusesAndPreservesUnknownValue(
        int statusRaw,
        string expected)
    {
        Assert.Equal(
            expected,
            ExecutableTrustVerifier.DescribeFailure((ExecutableTrustStatus)statusRaw));
    }
}

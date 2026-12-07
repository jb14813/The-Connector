using System;
using System.ComponentModel;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class SshHostKeyScannerTests
{
    [Fact]
    public void CreateStartInfo_HidesSshKeyscanWindow()
    {
        var psi = SshHostKeyScanner.CreateStartInfo(
            @"C:\Windows\System32\OpenSSH\ssh-keyscan.exe",
            "127.0.0.1",
            22);

        Assert.False(psi.UseShellExecute);
        Assert.True(psi.RedirectStandardOutput);
        Assert.True(psi.RedirectStandardError);
        Assert.True(psi.CreateNoWindow);
    }

    [Fact]
    public void CreateStartInfo_UsesExactArgumentListAndKeepsHostSingle()
    {
        const string hostileHost = "host.example & calc.exe";

        var psi = SshHostKeyScanner.CreateStartInfo(
            @"C:\Windows\System32\OpenSSH\ssh-keyscan.exe",
            hostileHost,
            2222);

        Assert.Equal(@"C:\Windows\System32\OpenSSH\ssh-keyscan.exe", psi.FileName);
        Assert.Equal(
            new[] { "-T", "5", "-p", "2222", hostileHost },
            psi.ArgumentList);
        Assert.False(psi.UseShellExecute);
    }

    [Fact]
    public void FingerprintFromBase64_UsesSha256WithoutPadding()
    {
        // "abc" has the independently known SHA-256 digest
        // ba7816bf...f20015ad. OpenSSH fingerprints encode that digest as
        // unpadded Base64.
        var fingerprint = SshHostKeyScanner.FingerprintFromBase64("YWJj");

        Assert.Equal("ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0", fingerprint);
    }

    [Fact]
    public void ParseOutput_ValidKeysAndNoise_ReturnsExactPresentedKeysInOrder()
    {
        const string output =
            "# ssh-keyscan diagnostic comment\r\n" +
            "malformed\n" +
            "host.example ssh-ed25519 YWJj comment\r\n" +
            "@cert-authority host.example ssh-rsa YWJj\n" +
            "[host.example]:2222 ssh-rsa ZGVm\r\n";

        var keys = SshHostKeyScanner.ParseOutput(output);

        Assert.Collection(
            keys,
            key => Assert.Equal(
                new SshHostKeyPresented(
                    "ssh-ed25519",
                    "YWJj",
                    "ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0",
                    null),
                key),
            key => Assert.Equal(
                new SshHostKeyPresented(
                    "ssh-rsa",
                    "ZGVm",
                    "y4N5rCCYqhZQKeOTilHaC87PwAj9Z5X0AReGR/lsWzQ",
                    null),
                key));
    }

    [Fact]
    public void ParseOutput_InvalidBase64_FailsClosed()
    {
        var error = Assert.Throws<FormatException>(() =>
            SshHostKeyScanner.ParseOutput("host.example ssh-ed25519 definitely-not-base64!"));

        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void Scan_WhitespaceToolPath_FailsClosedBeforeProcessLaunch()
    {
        var scanner = new SshHostKeyScanner("  ");

        var error = Assert.Throws<InvalidOperationException>(
            () => scanner.Scan("127.0.0.1", 22));

        Assert.Equal("ssh-keyscan.exe is not available.", error.Message);
    }

    [Fact]
    public void Scan_ExplicitSystemCommandWithNoKeyOutput_ReturnsEmpty()
    {
        var whereExecutable = Path.Combine(Environment.SystemDirectory, "where.exe");
        Assert.True(File.Exists(whereExecutable), $"Missing Windows system utility: {whereExecutable}");
        var scanner = new SshHostKeyScanner(whereExecutable);

        var keys = scanner.Scan("ignored.example", 22);

        Assert.Empty(keys);
    }

    [Fact]
    public void Scan_MissingExecutable_PropagatesProcessStartFailure()
    {
        var missingExecutable = Path.Combine(
            Path.GetTempPath(),
            $"theconnector-missing-keyscan-{Guid.NewGuid():N}.exe");
        Assert.False(File.Exists(missingExecutable));
        var scanner = new SshHostKeyScanner(missingExecutable);

        Assert.Throws<Win32Exception>(() => scanner.Scan("ignored.example", 22));
    }
}

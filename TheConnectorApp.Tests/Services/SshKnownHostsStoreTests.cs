using System;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class SshKnownHostsStoreTests
{
    [Fact]
    public void ParseLine_ParsesPlainKnownHostsLine()
    {
        var entry = SshKnownHostEntry.TryParse("10.1.2.3 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey comment");

        Assert.NotNull(entry);
        Assert.Equal("10.1.2.3", entry!.HostPatternText);
        Assert.Equal("ssh-ed25519", entry.KeyType);
        Assert.Equal("AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey", entry.Base64Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("# comment")]
    [InlineData("host.example ssh-ed25519")]
    [InlineData("@revoked host.example ssh-ed25519")]
    [InlineData("@cert-authority host.example ssh-ed25519 KEY")]
    public void ParseLine_RejectsBlankCommentIncompleteAndUnsupportedLines(string? line)
    {
        Assert.Null(SshKnownHostEntry.TryParse(line!));
    }

    [Fact]
    public void ParseLine_ParsesRevokedMarkerAndPreservesOriginalLine()
    {
        const string line = "@revoked host.example ssh-rsa REVOKEDKEY operator-note";

        var entry = Assert.IsType<SshKnownHostEntry>(SshKnownHostEntry.TryParse(line));

        Assert.True(entry.IsRevoked);
        Assert.Equal("host.example", entry.HostPatternText);
        Assert.Equal("ssh-rsa", entry.KeyType);
        Assert.Equal("REVOKEDKEY", entry.Base64Key);
        Assert.Equal(line, entry.OriginalLine);
    }

    [Theory]
    [InlineData("example", true)]
    [InlineData("example-host", true)]
    [InlineData("exampl", false)]
    [InlineData("other-example", false)]
    public void FindPlaintextEntries_RevokedTrailingWildcardHonorsPrefix(
        string host,
        bool expectedMatch)
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "@revoked example* ssh-ed25519 REVOKEDKEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);

            var entries = store.Find(host);
            if (!expectedMatch)
            {
                Assert.Empty(entries);
                return;
            }

            var entry = Assert.Single(entries);
            Assert.True(entry.IsRevoked);
            Assert.Equal("REVOKEDKEY", entry.Base64Key);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindPlaintextEntries_MatchesCommaSeparatedHostPatterns()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3,example,!other* ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);

            var entries = store.Find("example");

            Assert.Single(entries);
            Assert.Equal("ssh-ed25519", entries[0].KeyType);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("example,!example")]
    [InlineData("!example,example")]
    [InlineData("example,!*")]
    [InlineData("example,!exam?le")]
    public void FindPlaintextEntries_MatchingNegationRejectsEntireLine(string hostPatterns)
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, $"{hostPatterns} ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);

            var entries = store.Find("example");

            Assert.Empty(entries);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindPlaintextEntries_DoesNotBroadenPositiveWildcardTrustWithoutSshKeygen()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "*.example ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);

            var entries = store.Find("host.example");

            Assert.Empty(entries);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindPlaintextEntries_DoesNotRequireWorkingSshKeygen()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "example ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey\n");
            var missingSshKeygen = Path.Combine(dir.FullName, "missing-ssh-keygen.exe");
            var store = new SshKnownHostsStore(path, missingSshKeygen);

            var entries = store.Find("example");

            Assert.Single(entries);
            Assert.Equal("ssh-ed25519", entries[0].KeyType);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReplacePlaintext_RemovesOldHostAndAppendsAcceptedKey()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 OLDKEY\nother ssh-ed25519 OTHERKEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var key = new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "newfp", null);

            store.Replace(identity, key, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("OLDKEY", text);
            Assert.Contains("other ssh-ed25519 OTHERKEY", text);
            Assert.Contains("10.1.2.3 ssh-ed25519 NEWKEY theconnector accepted 2026-05-01T12:00:00.0000000+00:00", text);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReplacePlaintext_PreservesRevokedKeyWhileReplacingTrustedKey()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(
                path,
                "@revoked 10.1.2.3 ssh-ed25519 REVOKED\n10.1.2.3 ssh-ed25519 OLDTRUST\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var key = new SshHostKeyPresented("ssh-ed25519", "NEWTRUST", "newfp", null);

            store.Replace(identity, key, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

            var lines = File.ReadAllLines(path);
            Assert.Contains("@revoked 10.1.2.3 ssh-ed25519 REVOKED", lines);
            Assert.DoesNotContain(lines, line => line.Contains("OLDTRUST", StringComparison.Ordinal));
            Assert.Contains(
                "10.1.2.3 ssh-ed25519 NEWTRUST theconnector accepted 2026-05-01T12:00:00.0000000+00:00",
                lines);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReplacePlaintext_RemovesApplicableWildcardTrustButPreservesNegatedExclusion()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(
                path,
                "*.example ssh-ed25519 OLDAPPLIES\n*.example,!host.example ssh-ed25519 OLDEXCLUDED\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("host.example", 22, "SN-123");
            var key = new SshHostKeyPresented("ssh-ed25519", "NEWTRUST", "newfp", null);

            store.Replace(identity, key, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

            var lines = File.ReadAllLines(path);
            Assert.DoesNotContain(lines, line => line.Contains("OLDAPPLIES", StringComparison.Ordinal));
            Assert.Contains("*.example,!host.example ssh-ed25519 OLDEXCLUDED", lines);
            Assert.Contains(
                "host.example ssh-ed25519 NEWTRUST theconnector accepted 2026-05-01T12:00:00.0000000+00:00",
                lines);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReplaceAllPlaintext_RemovesOldHostAndAppendsAllAcceptedKeys()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 OLDKEY\nother ssh-ed25519 OTHERKEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var keys = new[]
            {
                new SshHostKeyPresented("ssh-ed25519", "NEWED25519", "edfp", null),
                new SshHostKeyPresented("ecdsa-sha2-nistp256", "NEWECDSA", "ecfp", null),
            };

            store.ReplaceAll(identity, keys, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("OLDKEY", text);
            Assert.Contains("other ssh-ed25519 OTHERKEY", text);
            Assert.Contains("10.1.2.3 ssh-ed25519 NEWED25519 theconnector accepted 2026-05-01T12:00:00.0000000+00:00", text);
            Assert.Contains("10.1.2.3 ecdsa-sha2-nistp256 NEWECDSA theconnector accepted 2026-05-01T12:00:00.0000000+00:00", text);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReplaceAll_WithNoValidKeys_LeavesExistingTrustAnchorByteForByteIntact()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 TRUSTEDKEY existing-comment\r\nother ssh-rsa OTHERKEY\r\n");
            var originalBytes = File.ReadAllBytes(path);
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var invalidKeys = new[]
            {
                new SshHostKeyPresented("", "NEWKEY", "fp-1", null),
                new SshHostKeyPresented("ssh-ed25519", " ", "fp-2", null),
            };

            var error = Assert.Throws<InvalidOperationException>(() =>
                store.ReplaceAll(identity, invalidKeys, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero)));

            Assert.Equal("No SSH host keys were available to write.", error.Message);
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp"));
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.old"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReplaceAll_DuplicateKeys_WritesOneEntryPerDistinctKey()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 OLDKEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var duplicateKeys = new[]
            {
                new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "fp-1", null),
                new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "fp-2", "md5"),
            };

            store.ReplaceAll(
                identity,
                duplicateKeys,
                new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

            Assert.Collection(
                File.ReadAllLines(path),
                line => Assert.Equal(
                    "10.1.2.3 ssh-ed25519 NEWKEY theconnector accepted 2026-05-01T12:00:00.0000000+00:00",
                    line));
            var entries = store.Find(identity.KnownHostName);
            var entry = Assert.Single(entries);
            Assert.Equal("ssh-ed25519", entry.KeyType);
            Assert.Equal("NEWKEY", entry.Base64Key);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Find_WhenPlaintextMissesAndSshKeygenIsMissing_ReturnsEmptyWithoutChangingFile()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "other ssh-ed25519 OTHERKEY\n");
            var originalBytes = File.ReadAllBytes(path);
            var missingSshKeygen = Path.Combine(dir.FullName, "missing-ssh-keygen.exe");
            var store = new SshKnownHostsStore(path, missingSshKeygen);

            var entries = store.Find("not-present");

            Assert.Empty(entries);
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Find_WithHashedEntryAndNoSshKeygen_DoesNotTrustPlaintextShortcut()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(
                path,
                "example ssh-ed25519 KEY\n@revoked |1|salt|hash ssh-ed25519 KEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);

            var entries = store.Find("example");

            Assert.Empty(entries);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Replace_WithoutSshKeygen_FailsClosedWhenAnyHashedLineExists()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "|1|salt|hash ssh-ed25519 HASHEDKEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var key = new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "newfp", null);

            var ex = Assert.Throws<InvalidOperationException>((Action)(() =>
                store.Replace(identity, key, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero))));

            Assert.Contains("hashed known_hosts", ex.Message);
            Assert.DoesNotContain("NEWKEY", File.ReadAllText(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Replace_WithoutSshKeygen_FailsClosedWhenMarkerPrecedesHashedHost()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "@revoked |1|salt|hash ssh-ed25519 HASHEDKEY\n");
            var originalBytes = File.ReadAllBytes(path);
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var key = new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "newfp", null);

            var ex = Assert.Throws<InvalidOperationException>((Action)(() =>
                store.Replace(identity, key, new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero))));

            Assert.Contains("hashed known_hosts", ex.Message);
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void CreateSshKeygenStartInfo_HidesWindowAndPreservesArgumentBoundaries()
    {
        const string sshKeygenPath = @"C:\Windows\System32\OpenSSH\ssh-keygen.exe";
        const string hostileHost = "host name & calc.exe";
        const string knownHostsPath = @"C:\test data\known_hosts";

        var psi = SshKnownHostsStore.CreateSshKeygenStartInfo(
            sshKeygenPath,
            "-R",
            hostileHost,
            "-f",
            knownHostsPath);

        Assert.Equal(sshKeygenPath, psi.FileName);
        Assert.Equal(new[] { "-R", hostileHost, "-f", knownHostsPath }, psi.ArgumentList);
        Assert.Equal(string.Empty, psi.Arguments);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.RedirectStandardOutput);
        Assert.True(psi.RedirectStandardError);
        Assert.True(psi.CreateNoWindow);
    }
}

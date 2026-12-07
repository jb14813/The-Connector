using System;
using System.IO;
using System.Linq;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class SshHostKeyVerifierTests
{
    [Fact]
    public void VerifyAll_NoPresentedKeys_ReturnsUntrustedWithoutPromptOrWrite()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ =>
                {
                    promptCount++;
                    return SshHostKeyPromptDecision.Accept;
                });

            var result = verifier.VerifyAll(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                Array.Empty<SshHostKeyPresented>(),
                allowPrompt: true);

            Assert.False(result.Trusted);
            Assert.Null(result.PromptKind);
            Assert.Equal(0, promptCount);
            Assert.False(File.Exists(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void VerifyAll_BlankPresentedKeyFields_ReturnsUntrustedWithoutPromptOrWrite()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ =>
                {
                    promptCount++;
                    return SshHostKeyPromptDecision.Accept;
                });
            SshHostKeyPresented[] unusableKeys =
            [
                new(" ", "KEY", "fp-type", null),
                new("ssh-ed25519", " ", "fp-key", null),
            ];

            var result = verifier.VerifyAll(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                unusableKeys,
                allowPrompt: true);

            Assert.False(result.Trusted);
            Assert.Null(result.PromptKind);
            Assert.Equal(0, promptCount);
            Assert.False(File.Exists(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_MatchingKnownKey_ReturnsTrustedWithoutPrompt()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 KEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(store, _ =>
            {
                promptCount++;
                return SshHostKeyPromptDecision.Reject;
            });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "KEY", "fp", null),
                allowPrompt: true);

            Assert.True(result.Trusted);
            Assert.Equal(0, promptCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("*")]
    [InlineData("10.1.2.?")]
    public void Verify_RevokedMatchingKey_ReturnsUntrustedWithoutPrompt(string revokedHostPattern)
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(
                path,
                $"@revoked {revokedHostPattern} ssh-ed25519 KEY\n10.1.2.3 ssh-ed25519 KEY\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(store, _ =>
            {
                promptCount++;
                return SshHostKeyPromptDecision.Accept;
            });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "KEY", "fp", null),
                allowPrompt: true);

            Assert.False(result.Trusted);
            Assert.Null(result.PromptKind);
            Assert.Equal(0, promptCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_RevokedDifferentKey_DoesNotOverrideMatchingKnownKey()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(
                path,
                "@revoked 10.1.2.3 ssh-ed25519 OLD\n10.1.2.3 ssh-ed25519 CURRENT\n");
            var store = new SshKnownHostsStore(path, sshKeygenPath: null);
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(store, _ =>
            {
                promptCount++;
                return SshHostKeyPromptDecision.Reject;
            });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "CURRENT", "fp", null),
                allowPrompt: true);

            Assert.True(result.Trusted);
            Assert.Null(result.PromptKind);
            Assert.Equal(0, promptCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_SameKeyTextWithDifferentAlgorithm_IsChangedAndUntrusted()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            const string original = "10.1.2.3 ssh-rsa KEY\n";
            File.WriteAllText(path, original);
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ =>
                {
                    promptCount++;
                    return SshHostKeyPromptDecision.Accept;
                });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "KEY", "fp", null),
                allowPrompt: false);

            Assert.False(result.Trusted);
            Assert.Equal(SshHostKeyPromptKind.Changed, result.PromptKind);
            Assert.Equal(0, promptCount);
            Assert.Equal(original, File.ReadAllText(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_ChangedKeyRejected_ReturnsUntrustedAndSuppliesExistingKey()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 OLD\n");
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                request =>
                {
                    Assert.Equal(SshHostKeyPromptKind.Changed, request.Kind);
                    Assert.Equal("OLD", request.ExistingEntries.Single().Base64Key);
                    return SshHostKeyPromptDecision.Reject;
                });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "NEW", "newfp", null),
                allowPrompt: true);

            Assert.False(result.Trusted);
            Assert.Contains("OLD", File.ReadAllText(path));
            Assert.DoesNotContain("NEW", File.ReadAllText(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_ChangedKeyAccepted_ReplacesKnownHostsEntry()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 OLD\n");
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ => SshHostKeyPromptDecision.Accept);

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "NEW", "newfp", null),
                allowPrompt: true);

            var text = File.ReadAllText(path);
            Assert.True(result.Trusted);
            Assert.DoesNotContain("OLD", text);
            Assert.Contains("10.1.2.3 ssh-ed25519 NEW theconnector accepted", text);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_UnknownKeyAcceptedButStoreFails_ReturnsUntrustedWithoutDamagingBlocker()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var blockedParent = Path.Combine(dir.FullName, "blocked-parent");
            File.WriteAllText(blockedParent, "keep");
            var path = Path.Combine(blockedParent, "known_hosts");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                request =>
                {
                    promptCount++;
                    Assert.Equal(SshHostKeyPromptKind.Unknown, request.Kind);
                    Assert.Empty(request.ExistingEntries);
                    return SshHostKeyPromptDecision.Accept;
                });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "NEW", "newfp", null),
                allowPrompt: true);

            Assert.False(result.Trusted);
            Assert.Equal(SshHostKeyPromptKind.Unknown, result.PromptKind);
            Assert.Equal(1, promptCount);
            Assert.Equal("keep", File.ReadAllText(blockedParent));
            Assert.False(File.Exists(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void VerifyAll_UnknownKeysAccepted_PromptsOnceAndStoresAllKeys()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                request =>
                {
                    promptCount++;
                    Assert.Equal(SshHostKeyPromptKind.Unknown, request.Kind);
                    Assert.Equal("ssh-ed25519", request.PresentedKey.KeyType);
                    return SshHostKeyPromptDecision.Accept;
                });

            var result = verifier.VerifyAll(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new[]
                {
                    new SshHostKeyPresented("ssh-ed25519", "NEWED25519", "edfp", null),
                    new SshHostKeyPresented("ecdsa-sha2-nistp256", "NEWECDSA", "ecfp", null),
                },
                allowPrompt: true);

            var text = File.ReadAllText(path);
            Assert.True(result.Trusted);
            Assert.Equal(1, promptCount);
            Assert.Contains("10.1.2.3 ssh-ed25519 NEWED25519 theconnector accepted", text);
            Assert.Contains("10.1.2.3 ecdsa-sha2-nistp256 NEWECDSA theconnector accepted", text);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("ecdsa-sha2-nistp256", "ssh-ed25519", "ssh-ed25519")]
    [InlineData("ssh-rsa", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256")]
    [InlineData("ssh-dss", "rsa-sha2-512", "rsa-sha2-512")]
    public void VerifyAll_PromptPrefersModernHostKey(
        string firstKeyType,
        string secondKeyType,
        string expectedPromptKeyType)
    {
        var dir = Directory.CreateTempSubdirectory("tc-hostkey-priority-");
        try
        {
            string? promptedKeyType = null;
            var storePath = Path.Combine(dir.FullName, "known_hosts");
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(storePath, sshKeygenPath: null),
                request =>
                {
                    promptedKeyType = request.PresentedKey.KeyType;
                    return SshHostKeyPromptDecision.Reject;
                });

            var result = verifier.VerifyAll(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                [
                    new SshHostKeyPresented(firstKeyType, "FIRST", "first-fp", null),
                    new SshHostKeyPresented(secondKeyType, "SECOND", "second-fp", null),
                ],
                allowPrompt: true);

            Assert.False(result.Trusted);
            Assert.Equal(expectedPromptKeyType, promptedKeyType);
            Assert.False(File.Exists(storePath));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_ChangedKeyWithoutPrompt_ReturnsUntrustedWithoutPrompt()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 OLD\n");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ =>
                {
                    promptCount++;
                    return SshHostKeyPromptDecision.Accept;
                });

            var result = verifier.Verify(
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                new SshHostKeyPresented("ssh-ed25519", "NEW", "newfp", null),
                allowPrompt: false);

            Assert.False(result.Trusted);
            Assert.Equal(0, promptCount);
            Assert.Contains("OLD", File.ReadAllText(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Verify_NoPromptRejectThenPromptAcceptThenNoPromptTrust_MatchesRetryFlow()
    {
        var dir = Directory.CreateTempSubdirectory("tc-known-hosts-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                request =>
                {
                    promptCount++;
                    Assert.Equal("NEW", request.PresentedKey.Base64Key);
                    return SshHostKeyPromptDecision.Accept;
                });
            var identity = SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123");
            var presented = new SshHostKeyPresented("ssh-ed25519", "NEW", "newfp", null);

            var firstAttempt = verifier.Verify(identity, presented, allowPrompt: false);
            var approval = verifier.Verify(identity, presented, allowPrompt: true);
            var retryAttempt = verifier.Verify(identity, presented, allowPrompt: false);

            Assert.False(firstAttempt.Trusted);
            Assert.Equal(SshHostKeyPromptKind.Unknown, firstAttempt.PromptKind);
            Assert.True(approval.Trusted);
            Assert.True(retryAttempt.Trusted);
            Assert.Null(retryAttempt.PromptKind);
            Assert.Equal(1, promptCount);
            Assert.Contains("10.1.2.3 ssh-ed25519 NEW theconnector accepted", File.ReadAllText(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

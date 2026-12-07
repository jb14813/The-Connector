using System;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class SshNetHostKeyGateTests
{
    [Fact]
    public void Evaluate_WhenKnownKeyMatches_TrustsWithoutPendingApproval()
    {
        var dir = Directory.CreateTempSubdirectory("tc-hostkey-gate-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            File.WriteAllText(path, "10.1.2.3 ssh-ed25519 KEY\n");
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ =>
                {
                    promptCount++;
                    return SshHostKeyPromptDecision.Reject;
                });
            var gate = new SshNetHostKeyGate(
                verifier,
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                NetLogCategory.Ssh,
                tabSlug: "tab-1",
                source: "main");

            var trusted = gate.Evaluate(new SshHostKeyPresented("ssh-ed25519", "KEY", "fp", null));

            Assert.True(trusted);
            Assert.False(gate.HasPendingApproval);
            Assert.Equal(0, promptCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Evaluate_WhenUnknownKey_CapturesPendingApprovalWithoutPrompting()
    {
        var dir = Directory.CreateTempSubdirectory("tc-hostkey-gate-");
        try
        {
            var promptCount = 0;
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(Path.Combine(dir.FullName, "known_hosts"), sshKeygenPath: null),
                _ =>
                {
                    promptCount++;
                    return SshHostKeyPromptDecision.Accept;
                });
            var gate = new SshNetHostKeyGate(
                verifier,
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                NetLogCategory.Ssh,
                tabSlug: "tab-1",
                source: "main");

            var trusted = gate.Evaluate(new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "newfp", null));

            Assert.False(trusted);
            Assert.True(gate.HasPendingApproval);
            Assert.Equal(0, promptCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void PromptForPendingApproval_WhenAccepted_WritesExactPresentedKey()
    {
        var dir = Directory.CreateTempSubdirectory("tc-hostkey-gate-");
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
                    Assert.Equal("NEWKEY", request.PresentedKey.Base64Key);
                    return SshHostKeyPromptDecision.Accept;
                });
            var gate = new SshNetHostKeyGate(
                verifier,
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                NetLogCategory.Ssh,
                tabSlug: "tab-1",
                source: "main");

            Assert.False(gate.Evaluate(new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "newfp", null)));

            var approved = gate.PromptForPendingApproval();

            Assert.True(approved);
            Assert.False(gate.HasPendingApproval);
            Assert.Equal(1, promptCount);
            Assert.Contains("10.1.2.3 ssh-ed25519 NEWKEY theconnector accepted", File.ReadAllText(path));
            Assert.False(gate.PromptForPendingApproval());
            Assert.Equal(1, promptCount);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void PromptForPendingApproval_WhenRejected_LeavesKnownHostsUntouched()
    {
        var dir = Directory.CreateTempSubdirectory("tc-hostkey-gate-");
        try
        {
            var path = Path.Combine(dir.FullName, "known_hosts");
            var verifier = new SshHostKeyVerifier(
                new SshKnownHostsStore(path, sshKeygenPath: null),
                _ => SshHostKeyPromptDecision.Reject);
            var gate = new SshNetHostKeyGate(
                verifier,
                SshHostKeyIdentity.ForEndpoint("10.1.2.3", 22, "SN-123"),
                NetLogCategory.Ssh,
                tabSlug: "tab-1",
                source: "main");

            Assert.False(gate.Evaluate(new SshHostKeyPresented("ssh-ed25519", "NEWKEY", "newfp", null)));

            var approved = gate.PromptForPendingApproval();

            Assert.False(approved);
            Assert.True(File.Exists(path) is false || !File.ReadAllText(path).Contains("NEWKEY"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

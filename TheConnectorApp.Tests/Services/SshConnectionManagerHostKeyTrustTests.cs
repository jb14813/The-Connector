using System;
using System.IO;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class SshConnectionManagerHostKeyTrustTests
{
    [Fact]
    public async Task EnsureHostKeyTrustedOnPortAsync_WhenUserAccepts_RetriesAfterWritingKnownHost()
    {
        using var tempDir = TempDirectory.Create();
        var store = new SshKnownHostsStore(Path.Combine(tempDir.Path, "known_hosts"), sshKeygenPath: null);
        var promptCount = 0;
        var verifier = new SshHostKeyVerifier(store, _ =>
        {
            promptCount++;
            return SshHostKeyPromptDecision.Accept;
        });
        using var manager = new SshConnectionManager(verifier);
        var identity = SshHostKeyIdentity.ForCcsTunnel("127.0.0.1", 45678, "tab123", "TAIL-1");
        var presented = new SshHostKeyPresented("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAITEST", "testfp", null);
        var attempts = 0;

        manager.EnsureHostKeyTrustedOnPortOnceForTest = (_, _, _, _, attemptIdentity, _, source) =>
        {
            attempts++;
            var gate = new SshNetHostKeyGate(verifier, attemptIdentity, NetLogCategory.Ssh, "tab123", source);
            if (attempts == 1)
            {
                gate.Evaluate(presented);
                return (false, "rejected pending user approval", gate);
            }

            return (true, string.Empty, gate);
        };

        var result = await manager.EnsureHostKeyTrustedOnPortAsync(
            "127.0.0.1", 45678, "ccs", "pass", identity, TimeSpan.FromSeconds(1), "ccs-shell");

        Assert.True(result.Success);
        Assert.Equal(2, attempts);
        Assert.Equal(1, promptCount);
        Assert.Single(store.Find(identity.KnownHostName));
    }

    [Fact]
    public async Task EnsureHostKeyTrustedOnPortAsync_WhenUserRejects_DoesNotRetry()
    {
        using var tempDir = TempDirectory.Create();
        var store = new SshKnownHostsStore(Path.Combine(tempDir.Path, "known_hosts"), sshKeygenPath: null);
        var verifier = new SshHostKeyVerifier(store, _ => SshHostKeyPromptDecision.Reject);
        using var manager = new SshConnectionManager(verifier);
        var identity = SshHostKeyIdentity.ForCcsTunnel("127.0.0.1", 45678, "tab123", "TAIL-1");
        var presented = new SshHostKeyPresented("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAITEST", "testfp", null);
        var attempts = 0;

        manager.EnsureHostKeyTrustedOnPortOnceForTest = (_, _, _, _, attemptIdentity, _, source) =>
        {
            attempts++;
            var gate = new SshNetHostKeyGate(verifier, attemptIdentity, NetLogCategory.Ssh, "tab123", source);
            gate.Evaluate(presented);
            return (false, "rejected pending user approval", gate);
        };

        var result = await manager.EnsureHostKeyTrustedOnPortAsync(
            "127.0.0.1", 45678, "ccs", "pass", identity, TimeSpan.FromSeconds(1), "ccs-shell");

        Assert.False(result.Success);
        Assert.Equal("SSH host key was not trusted.", result.Error);
        Assert.Equal(1, attempts);
        Assert.Empty(store.Find(identity.KnownHostName));
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path) => Path = path;

        public string Path { get; }

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tc-hostkey-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public void Dispose()
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}

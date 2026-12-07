using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace TheConnectorApp.Tests;

[Collection("CredentialStore")]
public sealed class CredentialStoreRdpTrackingTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"TheConnector-RdpTrackingTests-{Guid.NewGuid():N}");

    public CredentialStoreRdpTrackingTests()
    {
        Directory.CreateDirectory(_tempRoot);
        CredentialStore.RdpTermsrvTargetsPathOverrideForTest = Path.Combine(_tempRoot, "rdp_termsrv_targets.json");
    }

    public void Dispose()
    {
        CredentialStore.RdpTermsrvTargetsPathOverrideForTest = null;
        Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void TrackRdpHost_DedupesHostsCaseInsensitively()
    {
        CredentialStore.TrackRdpHost("10.1.2.3");
        CredentialStore.TrackRdpHost("10.1.2.3");
        CredentialStore.TrackRdpHost("HOSTNAME");
        CredentialStore.TrackRdpHost("hostname");

        var hosts = CredentialStore.LoadTrackedRdpHosts();

        Assert.Equal(["10.1.2.3", "HOSTNAME"], hosts);
    }

    [Fact]
    public void ForgetRdpHost_RemovesHostAndDeletesEmptyTrackingFile()
    {
        CredentialStore.TrackRdpHost("HOSTNAME");

        CredentialStore.ForgetRdpHost("hostname");

        Assert.Empty(CredentialStore.LoadTrackedRdpHosts());
        Assert.False(File.Exists(CredentialStore.RdpTermsrvTargetsPathOverrideForTest));
    }

    [Fact]
    public void CleanupTrackedRdpCredentials_DeletesEachTrackedHostAndClearsFile()
    {
        CredentialStore.TrackRdpHost("192.0.2.10");
        CredentialStore.TrackRdpHost("192.0.2.11");
        var deletedHosts = new List<string>();

        CredentialStore.CleanupTrackedRdpCredentials(host =>
        {
            deletedHosts.Add(host);
            return true;
        });

        Assert.Equal(["192.0.2.10", "192.0.2.11"], deletedHosts);
        Assert.Empty(CredentialStore.LoadTrackedRdpHosts());
        Assert.False(File.Exists(CredentialStore.RdpTermsrvTargetsPathOverrideForTest));
    }

    [Fact]
    public void CleanupTrackedRdpCredentials_RetainsHostsWhoseDeletionFailed()
    {
        CredentialStore.TrackRdpHost("192.0.2.10");
        CredentialStore.TrackRdpHost("192.0.2.11");
        var attemptedHosts = new List<string>();

        CredentialStore.CleanupTrackedRdpCredentials(host =>
        {
            attemptedHosts.Add(host);
            return host != "192.0.2.10";
        });

        Assert.Equal(["192.0.2.10", "192.0.2.11"], attemptedHosts);
        Assert.Equal(["192.0.2.10"], CredentialStore.LoadTrackedRdpHosts());
        Assert.True(File.Exists(CredentialStore.RdpTermsrvTargetsPathOverrideForTest));
    }
}

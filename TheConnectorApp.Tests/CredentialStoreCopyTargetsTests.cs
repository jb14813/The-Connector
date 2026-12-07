using System;
using System.Reflection;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

// CredentialStore's target prefix is process-global, so this class joins the
// serialized collection and scopes every write under a unique test prefix.
[Collection(CredentialStoreTestCollection.Name)]
public sealed class CredentialStoreCopyTargetsTests : IDisposable
{
    private readonly IDisposable _testScope = CredentialStore.UsePrefix($"TheConnector-Test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        foreach (var target in new[]
        {
            CredentialStore.TargetCopyStation, CredentialStore.TargetCopyRdp,
            CredentialStore.LegacyTargetCopySsh, CredentialStore.LegacyTargetCopyVnc
        })
        {
            try { CredentialStore.DeleteCredential(target); } catch { /* best effort */ }
        }

        _testScope.Dispose();
    }

    [Fact]
    public void CopyTargets_AreDistinctFromTheAircraftTargets()
    {
        var all = new[]
        {
            CredentialStore.TargetMain, CredentialStore.TargetCcs, CredentialStore.TargetRdp,
            CredentialStore.TargetVnc, CredentialStore.TargetCopyStation, CredentialStore.TargetCopyRdp,
            CredentialStore.LegacyTargetCopySsh, CredentialStore.LegacyTargetCopyVnc
        };

        Assert.Equal(all.Length, new System.Collections.Generic.HashSet<string>(all, StringComparer.Ordinal).Count);
        Assert.EndsWith("/CopyStation", CredentialStore.TargetCopyStation, StringComparison.Ordinal);
        Assert.EndsWith("/CopyRdp", CredentialStore.TargetCopyRdp, StringComparison.Ordinal);
        // The 7.10.x entry names, kept only so their values carry over and are then removed.
        Assert.EndsWith("/CopySsh", CredentialStore.LegacyTargetCopySsh, StringComparison.Ordinal);
        Assert.EndsWith("/CopyVnc", CredentialStore.LegacyTargetCopyVnc, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveAndLoadCopyStation_RoundTrips()
    {
        CredentialStore.SaveCopyStation("lab", "lab-secret");

        var loaded = CredentialStore.LoadCopyStation();

        Assert.Equal("lab", loaded?.Username);
        Assert.Equal("lab-secret", loaded?.Password);
    }

    [Fact]
    public void SaveAndLoadCopyRdp_RoundTrips()
    {
        CredentialStore.SaveCopyRdp("tech@example.com", "rdp-secret");

        var loaded = CredentialStore.LoadCopyRdp();

        Assert.Equal("tech@example.com", loaded?.Username);
        Assert.Equal("rdp-secret", loaded?.Password);
    }

    [Fact]
    public void SaveCopyRdp_UsernameOnly_IsStoredWithAnEmptyPassword()
    {
        // Username-only is a valid configuration: it prefills the Windows
        // prompt without supplying a password (spec section 7.2).
        CredentialStore.SaveCopyRdp("tech@example.com", string.Empty);

        var loaded = CredentialStore.LoadCopyRdp();

        Assert.Equal("tech@example.com", loaded?.Username);
        Assert.Equal(string.Empty, loaded?.Password);
    }

    [Fact]
    public void LoadCopyStation_WithOnlyTheLegacySshEntry_CarriesItOver()
    {
        WriteRaw(CredentialStore.LegacyTargetCopySsh, "lab", "lab-secret");

        var loaded = CredentialStore.LoadCopyStation();

        Assert.Equal("lab", loaded?.Username);
        Assert.Equal("lab-secret", loaded?.Password);
    }

    [Fact]
    public void LoadCopyStation_WithOnlyTheLegacyVncEntry_CarriesItOver()
    {
        WriteRaw(CredentialStore.LegacyTargetCopyVnc, "viewer", "vnc-secret");

        var loaded = CredentialStore.LoadCopyStation();

        Assert.Equal("viewer", loaded?.Username);
        Assert.Equal("vnc-secret", loaded?.Password);
    }

    [Fact]
    public void LoadCopyStation_PrefersTheMergedEntryOverTheLegacyOnes()
    {
        WriteRaw(CredentialStore.TargetCopyStation, "lab", "lab-secret");
        WriteRaw(CredentialStore.LegacyTargetCopySsh, "old-ssh", "old");
        WriteRaw(CredentialStore.LegacyTargetCopyVnc, "old-vnc", "old");

        var loaded = CredentialStore.LoadCopyStation();

        Assert.Equal("lab", loaded?.Username);
        Assert.Equal("lab-secret", loaded?.Password);
    }

    [Fact]
    public void SaveCopyStation_RemovesTheLegacyEntries()
    {
        WriteRaw(CredentialStore.LegacyTargetCopySsh, "lab", "old");
        WriteRaw(CredentialStore.LegacyTargetCopyVnc, "lab", "old");

        CredentialStore.SaveCopyStation("lab", "new");

        Assert.Null(ReadRaw(CredentialStore.LegacyTargetCopySsh));
        Assert.Null(ReadRaw(CredentialStore.LegacyTargetCopyVnc));
    }

    [Fact]
    public void DeleteCopyStation_RemovesTheMergedAndLegacyEntries()
    {
        CredentialStore.SaveCopyStation("lab", "lab-secret");
        WriteRaw(CredentialStore.LegacyTargetCopySsh, "lab", "old");
        WriteRaw(CredentialStore.LegacyTargetCopyVnc, "lab", "old");

        CredentialStore.DeleteCopyStation();

        Assert.Null(ReadRaw(CredentialStore.TargetCopyStation));
        Assert.Null(ReadRaw(CredentialStore.LegacyTargetCopySsh));
        Assert.Null(ReadRaw(CredentialStore.LegacyTargetCopyVnc));
    }

    [Fact]
    public void DeleteCredential_RemovesTheCopyRdpEntry()
    {
        CredentialStore.SaveCopyRdp("tech@example.com", "rdp-secret");
        CredentialStore.DeleteCredential(CredentialStore.TargetCopyRdp);

        Assert.Null(CredentialStore.LoadCopyRdp());
    }

    [Fact]
    public void CopyTargets_DoNotDisturbTheAircraftTargets()
    {
        CredentialStore.SaveRdp("aircraft-user", "aircraft-pass");
        CredentialStore.SaveCopyRdp("copy-user", "copy-pass");

        var aircraft = CredentialStore.LoadRdp();

        Assert.Equal("aircraft-user", aircraft?.Username);
        Assert.Equal("aircraft-pass", aircraft?.Password);
        try { CredentialStore.DeleteCredential(CredentialStore.TargetRdp); } catch { /* best effort */ }
    }

    [Fact]
    public void CopyStationsPage_NeverTouchesTheNormalCredentials()
    {
        // Every Copy save and delete, including the removal of the 7.10.0
        // SSH/VNC entries, must leave the aircraft SSH, CCS, RDP and VNC
        // credentials exactly as saved.
        CredentialStore.SaveMain("aircraft-ssh", "main-pass");
        CredentialStore.SaveCcs("aircraft-ccs", "ccs-pass");
        CredentialStore.SaveRdp("aircraft-rdp", "rdp-pass");
        CredentialStore.SaveVnc("vnc-pass");
        try
        {
            CredentialStore.SaveCopyStation("lab", "lab-secret");
            CredentialStore.SaveCopyRdp("tech@example.com", "eagle-secret");
            CredentialStore.DeleteCopyStation();
            CredentialStore.DeleteCredential(CredentialStore.TargetCopyRdp);

            Assert.Equal("aircraft-ssh", CredentialStore.LoadMain()?.Username);
            Assert.Equal("main-pass", CredentialStore.LoadMain()?.Password);
            Assert.Equal("aircraft-ccs", CredentialStore.LoadCcs()?.Username);
            Assert.Equal("ccs-pass", CredentialStore.LoadCcs()?.Password);
            Assert.Equal("aircraft-rdp", CredentialStore.LoadRdp()?.Username);
            Assert.Equal("rdp-pass", CredentialStore.LoadRdp()?.Password);
            Assert.Equal("vnc-pass", CredentialStore.LoadVncPassword());
        }
        finally
        {
            foreach (var target in new[] { CredentialStore.TargetMain, CredentialStore.TargetCcs, CredentialStore.TargetRdp, CredentialStore.TargetVnc })
            {
                try { CredentialStore.DeleteCredential(target); } catch { /* best effort */ }
            }
        }
    }

    // The legacy targets have no public writer any more, so the fallback tests
    // seed them through CredentialStore's own private writer.
    private static void WriteRaw(string target, string username, string password) =>
        (typeof(CredentialStore).GetMethod("WriteCredential", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("CredentialStore.WriteCredential was not found."))
            .Invoke(null, new object[] { target, username, password });

    // Null when the target holds nothing; reads one entry with no fallback.
    private static object? ReadRaw(string target) =>
        (typeof(CredentialStore).GetMethod("ReadCredential", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("CredentialStore.ReadCredential was not found."))
            .Invoke(null, new object[] { target, false });
}

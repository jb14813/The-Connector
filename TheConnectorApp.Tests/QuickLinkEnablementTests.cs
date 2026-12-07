using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

public class QuickLinkEnablementTests
{
    private static TailEntry Rochester() =>
        new TailEntry("ROCHESTER-OFFICE", "N/A", "10.0.0.1", string.Empty, "31800");
    private static TailEntry SnOrphan() =>
        new TailEntry("SN-Orphan", "SN-005", "10.0.0.1", string.Empty, "29962");
    private static TailEntry Normal() =>
        new TailEntry("N12345", "SN-005", "10.0.0.1", string.Empty, "12345");

    [Fact]
    public void Rochester_OnlyAssetPandaEnabled()
    {
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: false, qbReady: true, apReady: true,
            ftpLocalPath: @"C:\logs", currentEntry: Rochester());

        Assert.False(qb);
        Assert.True(ap);
        Assert.False(general);
        Assert.False(logs);
        Assert.False(flightAware);
    }

    [Fact]
    public void SnOrphan_KeepsQbApButNoFlightAware()
    {
        // SN-Orphan has a real serial (stays in QB + capture_systems) but no real
        // tail number, so FlightAware — which tracks by aircraft registration — is
        // disabled. Meridian/Logs (General) remain available.
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: false, qbReady: true, apReady: true,
            ftpLocalPath: @"C:\logs", currentEntry: SnOrphan());

        Assert.True(qb);
        Assert.True(ap);
        Assert.True(general);
        Assert.True(logs);
        Assert.False(flightAware);
    }

    [Fact]
    public void NormalAircraft_AllEnabledIncludingFlightAware()
    {
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: false, qbReady: true, apReady: true,
            ftpLocalPath: @"C:\logs", currentEntry: Normal());

        Assert.True(qb);
        Assert.True(ap);
        Assert.True(general);
        Assert.True(logs);
        Assert.True(flightAware);
    }

    [Fact]
    public void Rochester_AssetPandaTracksReadiness()
    {
        var (_, ap, _, _, _) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: false, qbReady: true, apReady: false,
            ftpLocalPath: @"C:\logs", currentEntry: Rochester());

        Assert.False(ap);  // AP follows apReady, not the restriction
    }

    [Fact]
    public void EmptyFtpPath_DisablesLogsOnly()
    {
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: false, qbReady: true, apReady: true,
            ftpLocalPath: "", currentEntry: Normal());

        Assert.True(qb);
        Assert.True(ap);
        Assert.True(general);
        Assert.False(logs);  // logs needs a configured path
        Assert.True(flightAware);
    }

    [Fact]
    public void Busy_DisablesEverything()
    {
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: true, qbReady: true, apReady: true,
            ftpLocalPath: @"C:\logs", currentEntry: Normal());

        Assert.False(qb);
        Assert.False(ap);
        Assert.False(general);
        Assert.False(logs);
        Assert.False(flightAware);
    }

    [Fact]
    public void NoTailSelected_DisablesEverything()
    {
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: false, busy: false, qbReady: true, apReady: true,
            ftpLocalPath: @"C:\logs", currentEntry: null);

        Assert.False(qb);
        Assert.False(ap);
        Assert.False(general);
        Assert.False(logs);
        Assert.False(flightAware);
    }

    [Fact]
    public void NullEntry_WithTail_NotRestrictedButNoFlightAware()
    {
        // Defensive: a selected tail with no resolved entry must not be treated as
        // AssetID-only (null guard). FlightAware still requires a confirmed real
        // (non-sentinel) tail, so it stays disabled when the entry is unknown.
        var (qb, ap, general, logs, flightAware) = Form1.ResolveQuickLinkEnablement(
            hasTailSelected: true, busy: false, qbReady: true, apReady: true,
            ftpLocalPath: @"C:\logs", currentEntry: null);

        Assert.True(qb);
        Assert.True(ap);
        Assert.True(general);
        Assert.True(logs);
        Assert.False(flightAware);
    }
}

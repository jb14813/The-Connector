using System;
using System.Collections.Generic;
using TheConnectorApp.CopyStations;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public sealed class CsvRefreshServiceGenericTests
{
    private static CsvSignature? Sig(string path) => new CsvSignature(path, new DateTime(2026, 9, 9, 0, 0, 0, DateTimeKind.Utc), 100);

    [Fact]
    public void Tick_LoadsGenericEntryTypeAndAppliesOnce()
    {
        var applied = new List<List<CopyStationEntry>>();
        using var service = new CsvRefreshService<CopyStationEntry>(new CsvRefreshServiceOptions<CopyStationEntry>
        {
            ResolvePath = () => @"C:\r\copy_station_info.csv",
            StatFile = Sig,
            LoadCsv = _ => [new CopyStationEntry("SGU", "St. George, UT", "Copy station", "c1", "10.0.0.1", "VNC")],
            ApplyOnUi = fresh => { applied.Add(fresh); return true; },
        });

        service.Tick();
        service.Tick(); // same signature: no second apply

        Assert.Single(applied);
        Assert.Equal("c1", applied[0][0].DeviceName);
    }

    [Fact]
    public void Tick_DropsParseWhenReportRootChangedBeforeApply()
    {
        string path = @"C:\old\copy_station_info.csv";
        var applied = new List<List<CopyStationEntry>>();
        using var service = new CsvRefreshService<CopyStationEntry>(new CsvRefreshServiceOptions<CopyStationEntry>
        {
            ResolvePath = () => path,
            StatFile = Sig,
            LoadCsv = _ =>
            {
                // Simulate the Settings picker moving the report root mid-parse.
                path = @"C:\new\copy_station_info.csv";
                return [new CopyStationEntry("SGU", "St. George, UT", "Copy station", "c1", "10.0.0.1", "VNC")];
            },
            ApplyOnUi = fresh => { applied.Add(fresh); return true; },
        });

        service.Tick();
        Assert.Empty(applied); // old-path parse never lands

        service.Tick(); // next tick stats the NEW path and applies it
        Assert.Single(applied);
    }

    [Fact]
    public void ParserThrow_KeepsSignatureUnpublishedSoNextTickRetries()
    {
        int loads = 0;
        var applied = new List<List<CopyStationEntry>>();
        using var service = new CsvRefreshService<CopyStationEntry>(new CsvRefreshServiceOptions<CopyStationEntry>
        {
            ResolvePath = () => @"C:\r\copy_station_info.csv",
            StatFile = Sig,
            LoadCsv = _ => ++loads == 1
                ? throw new InvalidOperationException("torn write")
                : [new CopyStationEntry("SGU", "St. George, UT", "Copy station", "c1", "10.0.0.1", "VNC")],
            ApplyOnUi = fresh => { applied.Add(fresh); return true; },
        });

        service.Tick();
        service.Tick();

        Assert.Equal(2, loads);
        Assert.Single(applied);
    }

    [Fact]
    public void NonGenericTailEntryService_StillConstructsWithDefaults()
    {
        using var service = new CsvRefreshService(new CsvRefreshServiceOptions());
        Assert.NotNull(service);
    }
}

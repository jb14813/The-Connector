using System;
using System.IO;
using TheConnectorApp;
using Xunit;

namespace TheConnectorApp.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppPathsTestCollection
{
    public const string Name = "AppPaths";
}

[Collection(AppPathsTestCollection.Name)]
public sealed class AppPathsTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        $"TheConnector-AppPathsTests-{Guid.NewGuid():N}");

    public AppPathsTests()
    {
        AppPaths.SetPathOverrides(null, null);
        Directory.CreateDirectory(_testRoot);
    }

    [Fact]
    public void CsvPath_ExplicitOverride_WinsOverInstallerRelativeCsv()
    {
        var installerPath = CreateInstaller("explicit-override");
        var installerCsvPath = CreateCsv(Path.Combine(Path.GetDirectoryName(installerPath)!, "Reports"));
        var explicitCsvPath = Path.Combine(_testRoot, "chosen", "operator-selected.csv");

        AppPaths.SetPathOverrides(explicitCsvPath, installerPath);

        Assert.True(File.Exists(installerCsvPath));
        Assert.Equal(explicitCsvPath, AppPaths.CsvPath);
        Assert.Equal(installerPath, AppPaths.InstallerPath);
    }

    [Fact]
    public void TryGetCsvNearInstaller_PrefersReportsSubdirectory()
    {
        var installerPath = CreateInstaller("reports-first");
        var installerDirectory = Path.GetDirectoryName(installerPath)!;
        var reportsCsvPath = CreateCsv(Path.Combine(installerDirectory, "Reports"));
        var siblingCsvPath = CreateCsv(installerDirectory);
        AppPaths.SetPathOverrides(csvPath: null, installerPath);

        var result = AppPaths.TryGetCsvNearInstaller();

        Assert.True(File.Exists(siblingCsvPath));
        Assert.Equal(reportsCsvPath, result);
        Assert.Equal(reportsCsvPath, AppPaths.CsvPath);
    }

    [Fact]
    public void TryGetCsvNearInstaller_UsesSiblingWhenReportsCsvIsMissing()
    {
        var installerPath = CreateInstaller("sibling-fallback");
        var siblingCsvPath = CreateCsv(Path.GetDirectoryName(installerPath)!);
        AppPaths.SetPathOverrides(csvPath: null, installerPath);

        var result = AppPaths.TryGetCsvNearInstaller();

        Assert.Equal(siblingCsvPath, result);
        Assert.Equal(siblingCsvPath, AppPaths.CsvPath);
    }

    [Fact]
    public void CsvPath_NoCsvNearInstaller_FallsBackToDefault()
    {
        var installerPath = CreateInstaller("no-csv");
        AppPaths.SetPathOverrides(csvPath: null, installerPath);

        Assert.Null(AppPaths.TryGetCsvNearInstaller());
        Assert.Equal(AppPaths.DefaultCsvPath, AppPaths.CsvPath);
    }

    [Fact]
    public void SetPathOverrides_ChangingInstaller_InvalidatesPositiveCsvCache()
    {
        var firstInstaller = CreateInstaller("first-install");
        var firstCsv = CreateCsv(Path.Combine(Path.GetDirectoryName(firstInstaller)!, "Reports"));
        AppPaths.SetPathOverrides(csvPath: null, firstInstaller);
        Assert.Equal(firstCsv, AppPaths.TryGetCsvNearInstaller());

        var secondInstaller = CreateInstaller("second-install");
        var secondCsv = CreateCsv(Path.GetDirectoryName(secondInstaller)!);
        AppPaths.SetPathOverrides(csvPath: null, secondInstaller);

        Assert.Equal(secondCsv, AppPaths.TryGetCsvNearInstaller());
        Assert.Equal(secondCsv, AppPaths.CsvPath);
    }

    [Fact]
    public void SetPathOverrides_WhitespaceClearsBothOverrides()
    {
        var installerPath = CreateInstaller("whitespace-reset");
        var installerCsvPath = CreateCsv(Path.Combine(Path.GetDirectoryName(installerPath)!, "Reports"));
        var explicitCsvPath = Path.Combine(_testRoot, "selected-before-reset.csv");
        AppPaths.SetPathOverrides(explicitCsvPath, installerPath);
        Assert.Equal(installerPath, AppPaths.InstallerPath);
        Assert.Equal(explicitCsvPath, AppPaths.CsvPath);
        Assert.Equal(installerCsvPath, AppPaths.TryGetCsvNearInstaller());

        AppPaths.SetPathOverrides("  ", "\t");

        Assert.Null(AppPaths.InstallerPath);
        Assert.Null(AppPaths.TryGetCsvNearInstaller());
        Assert.Equal(AppPaths.DefaultCsvPath, AppPaths.CsvPath);
    }

    public void Dispose()
    {
        try
        {
            AppPaths.SetPathOverrides(null, null);
        }
        finally
        {
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, recursive: true);
            }
        }
    }

    private string CreateInstaller(string layoutName)
    {
        var directory = Path.Combine(_testRoot, layoutName);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "TheConnectorInstaller.exe");
        File.WriteAllBytes(path, []);
        return path;
    }

    private static string CreateCsv(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "aircraft_ip_report.csv");
        File.WriteAllText(path, "Tail,IP\nN123AB,192.0.2.10\n");
        return path;
    }
}

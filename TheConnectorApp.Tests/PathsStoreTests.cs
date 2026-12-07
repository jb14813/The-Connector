using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TheConnectorApp.Tests;

public class PathsStoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _pathsPath;
    private readonly string _legacyPathsPath;
    private readonly PathsStoreFile _store;

    public PathsStoreTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("tc-paths-store-").FullName;
        _pathsPath = Path.Combine(_tempRoot, "current", "paths.json");
        _legacyPathsPath = Path.Combine(_tempRoot, "legacy", "paths.json");
        _store = PathsStore.CreateFile(_pathsPath, _legacyPathsPath);
    }

    public void Dispose()
    {
        Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void Save_Load_RoundTrip_PreservesAllFields()
    {
        var data = new PathsData(
            CsvPath: @"C:\Reports\aircraft_ip_report.csv",
            InstallerPath: @"C:\VNC\Spookfish-VNC.vnc",
            FtpLocalPath: @"C:\FTP\Downloads",
            CcsFtpLocalPath: @"C:\CCS\FTP");

        _store.Save(data);
        var loaded = _store.Load();

        Assert.Equal(data.CsvPath, loaded.CsvPath);
        Assert.Equal(data.InstallerPath, loaded.InstallerPath);
        Assert.Equal(data.FtpLocalPath, loaded.FtpLocalPath);
        Assert.Equal(data.CcsFtpLocalPath, loaded.CcsFtpLocalPath);
    }

    [Fact]
    public void Load_NoFile_ReturnsAllNull()
    {
        if (File.Exists(_pathsPath))
        {
            File.Delete(_pathsPath);
        }

        var loaded = _store.Load();

        Assert.Null(loaded.CsvPath);
        Assert.Null(loaded.InstallerPath);
        Assert.Null(loaded.FtpLocalPath);
        Assert.Null(loaded.CcsFtpLocalPath);
    }

    [Fact]
    public void Load_NoFile_DoesNotCreateFile()
    {
        if (File.Exists(_pathsPath))
        {
            File.Delete(_pathsPath);
        }

        _store.Load();

        Assert.False(File.Exists(_pathsPath));
    }

    [Fact]
    public void Load_CurrentMissing_CopiesLegacyFileBeforeReading()
    {
        var legacyJson = """{"CsvPath":"C:\\legacy.csv","InstallerPath":"C:\\legacy-installer.exe"}""";
        Directory.CreateDirectory(Path.GetDirectoryName(_legacyPathsPath)!);
        File.WriteAllText(_legacyPathsPath, legacyJson, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal(@"C:\legacy.csv", loaded.CsvPath);
        Assert.Equal(@"C:\legacy-installer.exe", loaded.InstallerPath);
        Assert.True(File.Exists(_pathsPath));
        Assert.Equal(File.ReadAllBytes(_legacyPathsPath), File.ReadAllBytes(_pathsPath));
    }

    [Fact]
    public void Load_InvalidJson_ReturnsDefaults_DoesNotOverwriteFile()
    {
        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, "NOT VALID JSON {{{", Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Null(loaded.CsvPath);
        Assert.Null(loaded.FtpLocalPath);

        // File should NOT be overwritten — corrupted file is recoverable
        var contents = File.ReadAllText(_pathsPath, Encoding.UTF8);
        Assert.Equal("NOT VALID JSON {{{", contents);
    }

    [Fact]
    public void Load_WhitespaceStrings_SanitizedToNull()
    {
        var json = JsonSerializer.Serialize(new PathsData(
            CsvPath: "  ",
            InstallerPath: " ",
            FtpLocalPath: "   ",
            CcsFtpLocalPath: "  "));

        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, json, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Null(loaded.CsvPath);
        Assert.Null(loaded.InstallerPath);
        Assert.Null(loaded.FtpLocalPath);
        Assert.Null(loaded.CcsFtpLocalPath);
    }

    [Fact]
    public void Save_WhitespaceStrings_SanitizedBeforePersist()
    {
        var data = new PathsData(
            CsvPath: " ",
            InstallerPath: "  ",
            FtpLocalPath: "   ",
            CcsFtpLocalPath: " ");

        _store.Save(data);

        var raw = File.ReadAllText(_pathsPath, Encoding.UTF8);
        var reloaded = JsonSerializer.Deserialize<PathsData>(raw);

        Assert.NotNull(reloaded);
        Assert.Null(reloaded!.CsvPath);
        Assert.Null(reloaded.InstallerPath);
        Assert.Null(reloaded.FtpLocalPath);
        Assert.Null(reloaded.CcsFtpLocalPath);
    }

    [Fact]
    public void Load_OldTwoFieldJson_ReturnsNullForNewFields()
    {
        // Simulate a paths.json written by an older app version (only CsvPath/InstallerPath)
        var oldJson = """{"CsvPath":"C:\\old.csv","InstallerPath":"C:\\old.vnc"}""";

        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, oldJson, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal(@"C:\old.csv", loaded.CsvPath);
        Assert.Equal(@"C:\old.vnc", loaded.InstallerPath);
        Assert.Null(loaded.FtpLocalPath);
        Assert.Null(loaded.CcsFtpLocalPath);
    }

    [Fact]
    public void Load_LegacyVncPathJson_MigratesToInstallerPath()
    {
        // Simulate a pre-6.3.0 paths.json that used the old VncPath field.
        // The compatibility reader in PathsStore.Load() should carry it
        // forward into InstallerPath so users who upgrade the app without
        // re-running the 5.2.0 installer don't lose their update anchor.
        var legacyJson = """{"CsvPath":"C:\\old.csv","VncPath":"C:\\old.vnc"}""";

        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, legacyJson, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal(@"C:\old.csv", loaded.CsvPath);
        Assert.Equal(@"C:\old.vnc", loaded.InstallerPath);
        Assert.Null(loaded.FtpLocalPath);
        Assert.Null(loaded.CcsFtpLocalPath);
    }

    [Fact]
    public void Load_FileAbsentAfterPriorFailure_ClearsFallbackLatch()
    {
        // Reproduce the pre-6.3.4 scenario:
        //   1) corrupt paths.json causes Load to set LoadFellBackToDefaults=true
        //   2) file gets deleted (by user cleanup, an external tool, etc.)
        //   3) next Load should treat "no file" as a fresh-start state and
        //      clear the latch so subsequent Save calls can actually persist.
        //      Pre-fix, the latch stayed true and Save would refuse.
        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, "NOT VALID JSON {{{", Encoding.UTF8);

        _store.Load();
        Assert.True(_store.LoadFellBackToDefaults);

        File.Delete(_pathsPath);

        _store.Load();
        Assert.False(_store.LoadFellBackToDefaults);
    }

    [Fact]
    public void Load_JsonNull_ReturnsDefaultsAndMarksFileUnreadable()
    {
        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, "null", Encoding.UTF8);
        var originalBytes = File.ReadAllBytes(_pathsPath);

        var loaded = _store.Load();

        Assert.Null(loaded.CsvPath);
        Assert.Null(loaded.InstallerPath);
        Assert.Null(loaded.FtpLocalPath);
        Assert.Null(loaded.CcsFtpLocalPath);
        Assert.True(_store.LoadFellBackToDefaults);
        Assert.Equal(originalBytes, File.ReadAllBytes(_pathsPath));
    }

    [Fact]
    public void Load_InstallerPathPresent_DoesNotOverrideFromLegacyVncPath()
    {
        // If both InstallerPath and the legacy VncPath exist, InstallerPath
        // wins — we never want the legacy field to clobber a real value.
        var mixedJson = """{"CsvPath":"C:\\c.csv","InstallerPath":"C:\\new.exe","VncPath":"C:\\old.vnc"}""";

        var dir = Path.GetDirectoryName(_pathsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_pathsPath, mixedJson, Encoding.UTF8);

        var loaded = _store.Load();

        Assert.Equal(@"C:\new.exe", loaded.InstallerPath);
    }
}

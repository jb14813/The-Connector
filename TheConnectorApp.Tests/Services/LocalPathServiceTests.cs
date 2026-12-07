using System;
using System.Globalization;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public class LocalPathServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public LocalPathServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        Directory.Delete(_tempRoot, recursive: true);
    }

    // ------------------------------------------------------------------
    //  GetLocalPathIfExists
    // ------------------------------------------------------------------

    [Fact]
    public void GetLocalPathIfExists_ExistingDirectory_ReturnsPathAndNoWarning()
    {
        var result = LocalPathService.GetLocalPathIfExists(_tempRoot, "Test", out var warning);

        Assert.Equal(_tempRoot, result);
        Assert.Null(warning);
    }

    [Fact]
    public void GetLocalPathIfExists_NonExistentPath_ReturnsNullWithWarning()
    {
        var fakePath = Path.Combine(_tempRoot, "does_not_exist");

        var result = LocalPathService.GetLocalPathIfExists(fakePath, "FTP", out var warning);

        Assert.Null(result);
        Assert.NotNull(warning);
        Assert.Contains("FTP", warning);
        Assert.Contains(fakePath, warning);
    }

    [Fact]
    public void GetLocalPathIfExists_NullPath_ReturnsNullNoWarning()
    {
        var result = LocalPathService.GetLocalPathIfExists(null, "Test", out var warning);

        Assert.Null(result);
        Assert.Null(warning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void GetLocalPathIfExists_WhitespacePath_ReturnsNullNoWarning(string path)
    {
        var result = LocalPathService.GetLocalPathIfExists(path, "Test", out var warning);

        Assert.Null(result);
        Assert.Null(warning);
    }

    // ------------------------------------------------------------------
    //  PrepareLocalPathForTail
    // ------------------------------------------------------------------

    [Fact]
    public void PrepareLocalPathForTail_BothFlagsFalse_ReturnsBasePathUnchanged()
    {
        var result = LocalPathService.PrepareLocalPathForTail(
            _tempRoot, "someTail",
            ensureTailFolder: false, createDailyFolders: false,
            out var error);

        Assert.Equal(_tempRoot, result);
        Assert.Null(error);
    }

    [Fact]
    public void PrepareLocalPathForTail_EnsureTailFolder_CreatesTailSubfolder()
    {
        var result = LocalPathService.PrepareLocalPathForTail(
            _tempRoot, "MyTail",
            ensureTailFolder: true, createDailyFolders: false,
            out var error);

        Assert.NotNull(result);
        Assert.Null(error);
        Assert.EndsWith("MyTail", result);
        Assert.True(Directory.Exists(result));
    }

    [Fact]
    public void PrepareLocalPathForTail_CreateDailyFolders_UsesInvariantGregorianFolder()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        string? result;
        string? error;
        var before = DateOnly.FromDateTime(DateTime.Now);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            result = LocalPathService.PrepareLocalPathForTail(
                _tempRoot, null,
                ensureTailFolder: false, createDailyFolders: true,
                out error);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
        var after = DateOnly.FromDateTime(DateTime.Now);

        Assert.NotNull(result);
        Assert.Null(error);
        Assert.Contains(Path.GetFileName(result!), new[]
        {
            before.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            after.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        });
        Assert.True(Directory.Exists(result));
    }

    [Fact]
    public void PrepareLocalPathForTail_BothFlagsTrue_CreatesTailAndDailySubfolders()
    {
        var before = DateOnly.FromDateTime(DateTime.Now);
        var result = LocalPathService.PrepareLocalPathForTail(
            _tempRoot, "TAIL-42",
            ensureTailFolder: true, createDailyFolders: true,
            out var error);
        var after = DateOnly.FromDateTime(DateTime.Now);

        Assert.NotNull(result);
        Assert.Null(error);
        Assert.Contains("TAIL-42", result);
        Assert.Contains(Path.GetFileName(result!), new[]
        {
            before.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            after.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        });
        Assert.True(Directory.Exists(result));
    }

    [Fact]
    public void PrepareLocalPathForTail_IllegalBasePath_ReturnsNullWithError()
    {
        // A path containing NUL is invalid on all platforms
        var badPath = Path.Combine(_tempRoot, "bad\0dir");

        var result = LocalPathService.PrepareLocalPathForTail(
            badPath, null,
            ensureTailFolder: false, createDailyFolders: true,
            out var error);

        Assert.Null(result);
        Assert.NotNull(error);
        Assert.Contains("Could not prepare the FTP local folder", error);
    }
}

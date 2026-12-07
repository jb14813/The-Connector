using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class FtpLauncherTests
{
    [Fact]
    public void SanitizePathSegment_NullInput_ReturnsFallback()
    {
        // Arrange
        string? input = null;
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(fallback, result);
    }

    [Fact]
    public void SanitizePathSegment_EmptyString_ReturnsFallback()
    {
        // Arrange
        var input = string.Empty;
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(fallback, result);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData("\n")]
    [InlineData("  \t  \n  ")]
    public void SanitizePathSegment_WhitespaceOnly_ReturnsFallback(string input)
    {
        // Arrange
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(fallback, result);
    }

    [Theory]
    [InlineData("TAIL-123", "TAIL-123")]
    [InlineData("MyFolder", "MyFolder")]
    [InlineData("test_123", "test_123")]
    [InlineData("  ValidName  ", "ValidName")] // Should be trimmed
    public void SanitizePathSegment_CleanString_ReturnsUnchanged(string input, string expected)
    {
        // Arrange
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("file:name", "file_name")]
    [InlineData("file*name", "file_name")]
    [InlineData("file|name", "file_name")]
    [InlineData("file<>name", "file__name")]
    [InlineData("file?name", "file_name")]
    [InlineData("file\"name", "file_name")]
    [InlineData("C:\\path\\file", "C__path_file")]
    [InlineData("file/name", "file_name")]
    public void SanitizePathSegment_InvalidChars_ReplacedWithUnderscores(string input, string expected)
    {
        // Arrange
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(".", "default")]
    [InlineData("..", "default")]
    public void SanitizePathSegment_DotSegments_ReturnsFallback(string input, string expected)
    {
        // Arrange
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("...", "default")]
    [InlineData("TAIL.", "TAIL")]
    [InlineData("TAIL...", "TAIL")]
    public void SanitizePathSegment_TrailingDots_CannotAliasAnotherWindowsDirectory(
        string input, string expected)
    {
        const string fallback = "default";

        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("***", "___")]
    [InlineData(":<>|", "____")]
    [InlineData("???", "___")]
    public void SanitizePathSegment_AllInvalidChars_ReturnsUnderscores(string input, string expected)
    {
        // Arrange
        const string fallback = "default";

        // Act
        var result = FtpLauncher.SanitizePathSegment(input, fallback);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("prn.txt", "_prn.txt")]
    [InlineData("AUX", "_AUX")]
    [InlineData("nul.log", "_nul.log")]
    [InlineData("COM1", "_COM1")]
    [InlineData("com9.txt", "_com9.txt")]
    [InlineData("LPT1", "_LPT1")]
    [InlineData("lpt9.log", "_lpt9.log")]
    public void SanitizePathSegment_WindowsDeviceName_IsPrefixed(
        string input,
        string expected)
    {
        var result = FtpLauncher.SanitizePathSegment(input, "default");

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("COM0")]
    [InlineData("COM10")]
    [InlineData("LPT0")]
    [InlineData("LPT10")]
    [InlineData("CONSOLE")]
    [InlineData("NUL-device")]
    public void SanitizePathSegment_DeviceNameNearMiss_IsUnchanged(string input)
    {
        var result = FtpLauncher.SanitizePathSegment(input, "default");

        Assert.Equal(input, result);
    }
}

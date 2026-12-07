using System;
using System.Collections.Generic;
using System.IO;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

public class RemoteCommandServiceTests
{
    private const string ExpectedPath = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    [Fact]
    public void BuildSudoShellCommand_BasicCommand_PrependsSudoAndPath()
    {
        var result = RemoteCommandService.BuildSudoShellCommand("ls");

        Assert.StartsWith("sudo -S -p \"\" sh -c \"", result);
        Assert.Contains(ExpectedPath, result);
        Assert.Contains("ls", result);
        Assert.EndsWith("\"", result);
    }

    [Theory]
    [InlineData("echo \"hello\"", "echo \\\"hello\\\"")]
    [InlineData("grep \"pattern\" file.txt", "grep \\\"pattern\\\" file.txt")]
    [InlineData("cmd \"a\" \"b\"", "cmd \\\"a\\\" \\\"b\\\"")]
    public void BuildSudoShellCommand_CommandWithDoubleQuotes_EscapesQuotes(string input, string expectedEscaped)
    {
        var result = RemoteCommandService.BuildSudoShellCommand(input);

        Assert.Contains(expectedEscaped, result);
        Assert.StartsWith("sudo -S -p \"\" sh -c \"", result);
    }

    [Fact]
    public void BuildSudoShellCommand_CommandWithSpaces_WrapsCorrectly()
    {
        var result = RemoteCommandService.BuildSudoShellCommand("echo hello world");

        Assert.StartsWith("sudo -S -p \"\" sh -c \"", result);
        Assert.Contains(ExpectedPath, result);
        Assert.Contains("echo hello world", result);
    }

    [Fact]
    public void BuildShellCommand_BasicCommand_PrependsPathWithoutSudo()
    {
        var result = RemoteCommandService.BuildShellCommand("ls");

        Assert.StartsWith("sh -c \"", result);
        Assert.DoesNotContain("sudo", result);
        Assert.Contains(ExpectedPath, result);
        Assert.Contains("ls", result);
        Assert.EndsWith("\"", result);
    }

    [Theory]
    [InlineData("echo \"test\"", "echo \\\"test\\\"")]
    [InlineData("awk '{print \"value\"}'", "awk '{print \\\"value\\\"}'")]
    public void BuildShellCommand_CommandWithDoubleQuotes_EscapesQuotes(string input, string expectedEscaped)
    {
        var result = RemoteCommandService.BuildShellCommand(input);

        Assert.Contains(expectedEscaped, result);
        Assert.StartsWith("sh -c \"", result);
        Assert.DoesNotContain("sudo", result);
    }

    [Fact]
    public void BuildShellCommand_VerifiesPathPrefixPresent()
    {
        var result = RemoteCommandService.BuildShellCommand("pwd");

        Assert.Contains(ExpectedPath, result);
        Assert.Matches(@"sh -c ""PATH=.+ pwd""", result);
    }

    [Fact]
    public void GetOpenSshToolPath_PrefersDefaultWindowsOpenSshFolder()
    {
        var systemDirectory = @"C:\Windows\System32";
        var pathValue = @"C:\Tools";

        var result = RemoteCommandService.GetOpenSshToolPath(
            "ssh-keyscan.exe",
            systemDirectory,
            pathValue,
            candidate => candidate == @"C:\Windows\System32\OpenSSH\ssh-keyscan.exe" ||
                         candidate == @"C:\Tools\ssh-keyscan.exe");

        Assert.Equal(@"C:\Windows\System32\OpenSSH\ssh-keyscan.exe", result);
    }

    [Fact]
    public void GetOpenSshToolPath_WhenDefaultIsMissing_FallsBackToLocalPathInOrder()
    {
        var checkedPaths = new List<string>();

        var result = RemoteCommandService.GetOpenSshToolPath(
            "ssh.exe",
            @"C:\Windows\System32",
            @"C:\Tools;C:\Other",
            candidate =>
            {
                checkedPaths.Add(candidate);
                return candidate == @"C:\Tools\ssh.exe";
            });

        Assert.Equal(@"C:\Tools\ssh.exe", result);
        Assert.Equal(
            [@"C:\Windows\System32\OpenSSH\ssh.exe", @"C:\Tools\ssh.exe"],
            checkedPaths);
    }

    [Fact]
    public void FindOnPath_SkipsUncPathEntries()
    {
        var checkedPaths = new List<string>();
        var pathValue = @"\\fileserver\tools;""\\quoted-server\tools"";C:\Tools";

        var result = RemoteCommandService.FindOnPath(
            "ssh-keygen.exe",
            pathValue,
            candidate =>
            {
                checkedPaths.Add(candidate);
                return candidate == @"C:\Tools\ssh-keygen.exe";
            });

        Assert.Equal(@"C:\Tools\ssh-keygen.exe", result);
        Assert.DoesNotContain(checkedPaths, p => p.StartsWith(@"\\fileserver\", StringComparison.Ordinal));
        Assert.DoesNotContain(checkedPaths, p => p.Contains("quoted-server", StringComparison.Ordinal));
    }

    [Fact]
    public void FindOnPath_NormalizesQuotedLocalDirectory()
    {
        var checkedPaths = new List<string>();
        var pathValue = "  \"C:\\Program Files\\OpenSSH\"  ;C:\\Other";

        var result = RemoteCommandService.FindOnPath(
            "ssh.exe",
            pathValue,
            candidate =>
            {
                checkedPaths.Add(candidate);
                return candidate == @"C:\Program Files\OpenSSH\ssh.exe";
            });

        Assert.Equal(@"C:\Program Files\OpenSSH\ssh.exe", result);
        Assert.Equal([@"C:\Program Files\OpenSSH\ssh.exe"], checkedPaths);
    }

    [Fact]
    public void FindOnPath_WhenCandidateCheckThrows_ContinuesToNextEntry()
    {
        var checkedPaths = new List<string>();

        var result = RemoteCommandService.FindOnPath(
            "ssh.exe",
            @"C:\Broken;C:\Tools",
            candidate =>
            {
                checkedPaths.Add(candidate);
                if (candidate == @"C:\Broken\ssh.exe")
                    throw new IOException("candidate unavailable");
                return candidate == @"C:\Tools\ssh.exe";
            });

        Assert.Equal(@"C:\Tools\ssh.exe", result);
        Assert.Equal([@"C:\Broken\ssh.exe", @"C:\Tools\ssh.exe"], checkedPaths);
    }

    [Fact]
    public void FindOnPath_WhenNoLocalEntryMatches_ReturnsNullAfterCheckingEachEntry()
    {
        var checkedPaths = new List<string>();

        var result = RemoteCommandService.FindOnPath(
            "ssh.exe",
            @"C:\Tools;C:\Other",
            candidate =>
            {
                checkedPaths.Add(candidate);
                return false;
            });

        Assert.Null(result);
        Assert.Equal([@"C:\Tools\ssh.exe", @"C:\Other\ssh.exe"], checkedPaths);
    }
}

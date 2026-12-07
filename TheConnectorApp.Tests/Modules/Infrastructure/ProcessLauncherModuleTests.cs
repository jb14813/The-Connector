using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Infrastructure;

public class ProcessLauncherModuleTests
{
    [Fact]
    public void LaunchProcess_InjectedStarter_ReceivesExactStartInfo()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(SynchronizationContext.Current, display);
        var starter = new TestProcessStarter();
        var module = new ProcessLauncherModule(messenger, starter.Start);
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "notepad.exe",
            UseShellExecute = true
        };
        var result = module.LaunchProcess(psi, "Test Error");
        Assert.True(result);
        Assert.Same(psi, Assert.Single(starter.StartInfos));
        Assert.Collection(
            starter.Calls,
            launch => Assert.Equal(new TestProcessCall("notepad.exe", string.Empty), launch));
        Assert.Empty(display.Calls);
    }

    [Fact]
    public void LaunchProcess_ExistingConsoleExecutable_ReturnsTrueWithoutError()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(null, display);
        var module = new ProcessLauncherModule(messenger);
        var commandInterpreter = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.True(File.Exists(commandInterpreter), $"Missing Windows command interpreter: {commandInterpreter}");
        var psi = new ProcessStartInfo
        {
            FileName = commandInterpreter,
            Arguments = "/d /c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        var result = module.LaunchProcess(psi, "Console Launch Failed");

        Assert.True(result);
        Assert.Empty(display.Calls);
    }

    [Fact]
    public void LaunchProcess_MissingExecutable_ReturnsFalseAndRecordsExactErrorOnce()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(null, display);
        var module = new ProcessLauncherModule(messenger);
        var missingExecutable = Path.Combine(
            Path.GetTempPath(),
            $"theconnector-missing-{Guid.NewGuid():N}.exe");
        Assert.False(File.Exists(missingExecutable));
        var psi = new ProcessStartInfo
        {
            FileName = missingExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var result = module.LaunchProcess(psi, "Expected Launch Failure");

        Assert.False(result);
        Assert.Collection(
            display.Calls,
            message =>
            {
                Assert.Equal("Expected Launch Failure", message.Title);
                Assert.False(string.IsNullOrWhiteSpace(message.Text));
                Assert.Equal(MessageBoxButtons.OK, message.Buttons);
                Assert.Equal(MessageBoxIcon.Error, message.Icon);
                Assert.False(message.TopMost);
                Assert.False(message.IsDialog);
            });
    }

    [Fact]
    public void OpenFolder_InjectedStarter_ReceivesExplorerLaunch()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(SynchronizationContext.Current, display);
        var starter = new TestProcessStarter();
        var module = new ProcessLauncherModule(messenger, starter.Start);
        module.OpenFolder(@"C:\");

        var startInfo = Assert.Single(starter.StartInfos);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("explorer.exe", startInfo.FileName);
        Assert.Empty(startInfo.Arguments);
        Assert.Collection(startInfo.ArgumentList, argument => Assert.Equal(@"C:\", argument));
        Assert.Empty(display.Calls);
    }

    [Fact]
    public void OpenFolder_WhenStarterThrows_UsesExactErrorContract()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(null, display);
        var module = new ProcessLauncherModule(
            messenger,
            _ => throw new InvalidOperationException("explorer unavailable"));

        module.OpenFolder(@"C:\temp");

        Assert.Collection(
            display.Calls,
            call =>
            {
                Assert.Equal("Open Folder Failed", call.Title);
                Assert.Equal("explorer unavailable", call.Text);
                Assert.Equal(MessageBoxButtons.OK, call.Buttons);
                Assert.Equal(MessageBoxIcon.Error, call.Icon);
                Assert.False(call.TopMost);
                Assert.False(call.IsDialog);
            });
    }

    [Fact]
    public void LaunchProcess_DisposesReturnedProcess()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(null, display);
        var process = new DisposalTrackingProcess();
        var module = new ProcessLauncherModule(messenger, _ => process);

        var result = module.LaunchProcess(new ProcessStartInfo("unused.exe"), "Launch Failed");

        Assert.True(result);
        Assert.True(process.WasDisposed);
        Assert.Empty(display.Calls);
    }

    [Fact]
    public void CreateAndOpenFolder_InjectedStarter_RecordsLaunch()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(SynchronizationContext.Current, display);
        var starter = new TestProcessStarter();
        var module = new ProcessLauncherModule(messenger, starter.Start);
        var tempDir = Path.Combine(Path.GetTempPath(), $"ProcessLauncherTest_{Guid.NewGuid():N}");
        try
        {
            module.CreateAndOpenFolder(tempDir);
            Assert.True(Directory.Exists(tempDir));
            var startInfo = Assert.Single(starter.StartInfos);
            Assert.Equal("explorer.exe", startInfo.FileName);
            Assert.True(startInfo.UseShellExecute);
            Assert.Empty(startInfo.Arguments);
            Assert.Collection(startInfo.ArgumentList, argument => Assert.Equal(tempDir, argument));
            Assert.Empty(display.Calls);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CreateAndOpenFolder_PathOccupiedByFile_RecordsExactErrorWithoutLaunching()
    {
        var display = new TestMessageDisplay();
        var messenger = new MessagingModule(null, display);
        var starter = new TestProcessStarter();
        var module = new ProcessLauncherModule(messenger, starter.Start);
        var tempDir = Directory.CreateTempSubdirectory("tc-process-launcher-");
        try
        {
            var filePath = Path.Combine(tempDir.FullName, "already-a-file");
            File.WriteAllText(filePath, "occupied");

            module.CreateAndOpenFolder(filePath);

            Assert.Empty(starter.Calls);
            Assert.Collection(
                display.Calls,
                message =>
                {
                    const string prefix = "Failed to create folder:\n";
                    Assert.Equal("Folder Creation Error", message.Title);
                    Assert.StartsWith(prefix, message.Text, StringComparison.Ordinal);
                    Assert.False(string.IsNullOrWhiteSpace(message.Text[prefix.Length..]));
                    Assert.Equal(MessageBoxButtons.OK, message.Buttons);
                    Assert.Equal(MessageBoxIcon.Error, message.Icon);
                    Assert.False(message.TopMost);
                    Assert.False(message.IsDialog);
                });
            Assert.Equal("occupied", File.ReadAllText(filePath));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class DisposalTrackingProcess : Process
    {
        public bool WasDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}

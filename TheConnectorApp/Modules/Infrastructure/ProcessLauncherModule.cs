using System.Diagnostics;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules.Infrastructure;

internal sealed class ProcessLauncherModule
{
    private readonly MessagingModule _messenger;
    private readonly Func<ProcessStartInfo, Process?> _startProcess;

    public ProcessLauncherModule(
        MessagingModule messenger,
        Func<ProcessStartInfo, Process?>? startProcess = null)
    {
        _messenger = messenger;
        _startProcess = startProcess ?? Process.Start;
    }

    /// <summary>Starts an external process. Returns true on success, false if Process.Start threw.</summary>
    public bool LaunchProcess(ProcessStartInfo psi, string errorTitle)
    {
        try
        {
            _startProcess(psi)?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            AssistantLogger.Error(errorTitle, ex);
            _messenger.ShowError(errorTitle, ex.Message);
            return false;
        }
    }

    public void OpenFolder(string path)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = true
        };
        startInfo.ArgumentList.Add(path);
        LaunchProcess(startInfo, "Open Folder Failed");
    }

    public void CreateAndOpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            OpenFolder(path);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to create folder", ex);
            _messenger.ShowError("Folder Creation Error", $"Failed to create folder:\n{ex.Message}");
        }
    }
}

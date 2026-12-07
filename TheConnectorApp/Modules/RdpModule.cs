using TheConnectorApp;
using TheConnectorApp.Modules.Infrastructure;
using TheConnectorApp.Services;

namespace TheConnectorApp.Modules;

/// <summary>
/// Orchestrates RDP session launch: credential writing, file generation, mstsc launch.
/// Wraps RdpLauncher — does not replace it.
/// </summary>
internal sealed class RdpModule
{
    private readonly RdpLauncher _rdpLauncher;
    private readonly ProcessLauncherModule _processLauncher;
    private readonly Action<string, string, string> _writeTermsrvCredential;
    private readonly Action<string> _deleteTermsrvCredential;
    private bool _isConnecting;
    private readonly HashSet<string> _termsrvHosts = new(StringComparer.OrdinalIgnoreCase);

    public RdpModule(
        RdpLauncher rdpLauncher,
        ProcessLauncherModule processLauncher,
        Action<string, string, string>? writeTermsrvCredential = null,
        Action<string>? deleteTermsrvCredential = null)
    {
        _rdpLauncher = rdpLauncher ?? throw new ArgumentNullException(nameof(rdpLauncher));
        _processLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
        _writeTermsrvCredential = writeTermsrvCredential
            ?? CredentialStore.WriteRdpToCredentialManager;
        _deleteTermsrvCredential = deleteTermsrvCredential
            ?? CredentialStore.DeleteRdpFromCredentialManager;
    }

    public bool IsConnecting => _isConnecting;

    /// <summary>Raised when launch completes. Args: (launchError, driveWarning) — both may be null.</summary>
    public event Action<string?, string?>? LaunchCompleted;

    /// <summary>
    /// Write RDP credentials, generate .rdp file, and launch mstsc.
    /// </summary>
    public LaunchResult Launch(
        string targetIp,
        string username,
        string password,
        int desiredWidth,
        int desiredHeight,
        bool smartSizing,
        bool clipboardEnabled,
        bool autoReconnect,
        bool mapAllDrives,
        IReadOnlyList<string> extraFolders,
        // 2026-09-09 (v7.10.0): true skips the TERMSRV credential entirely and
        // lets mstsc prompt (the Copy companion's SSO path).
        bool promptForCredentials = false)
    {
        _isConnecting = true;
        string? completionError = null;
        string? completionWarning = null;
        bool shouldNotify = false;

        try
        {
            if (!promptForCredentials)
            {
                try
                {
                    // Write RDP credential to Windows Credential Manager
                    _writeTermsrvCredential(targetIp, username, password);
                    _termsrvHosts.Add(targetIp);
                }
                catch (Exception ex)
                {
                    AssistantLogger.Error("RDP credential store failed", ex);
                    completionError = $"Could not store RDP credential: {ex.Message}";
                    shouldNotify = true;
                    return LaunchResult.Failed;
                }
            }

            var psi = _rdpLauncher.LaunchMstsc(
                targetIp, username,
                desiredWidth, desiredHeight,
                smartSizing, clipboardEnabled, autoReconnect,
                mapAllDrives, extraFolders, promptForCredentials);

            bool started = psi != null && _processLauncher.LaunchProcess(psi, "RDP Launch Failed");
            bool thisLaunchOk = started && _rdpLauncher.LastLaunchError is null;

            if (!thisLaunchOk)
            {
                _rdpLauncher.CleanupPreparedLaunch();
                // Nothing to clean up when prompt mode never wrote a credential.
                if (!promptForCredentials)
                {
                    try
                    {
                        _deleteTermsrvCredential(targetIp);
                        _termsrvHosts.Remove(targetIp);
                    }
                    catch (Exception ex)
                    {
                        AssistantLogger.Error("RDP credential cleanup after launch failure failed", ex);
                    }
                }
            }

            completionError = thisLaunchOk
                ? null
                : (_rdpLauncher.LastLaunchError ?? "Process failed to start");
            completionWarning = _rdpLauncher.LastDriveWarning;
            shouldNotify = true;
            return thisLaunchOk ? LaunchResult.Launched : LaunchResult.Failed;
        }
        finally
        {
            _isConnecting = false;
            if (shouldNotify)
                LaunchCompleted?.Invoke(completionError, completionWarning);
        }
    }

    /// <summary>Persist RDP credentials to CredentialStore (called before launch).</summary>
    public static void PersistCredentials(string user, string pass)
    {
        try { CredentialStore.SaveRdp(user, pass); }
        catch (Exception ex) { AssistantLogger.Error("Failed to persist RDP credentials", ex); }
    }

    public void CleanupTempDrives()
    {
        _rdpLauncher.CleanupTempDrives();
    }

    /// <summary>
    /// Removes TERMSRV credentials from Windows Credential Manager for the
    /// last host this module wrote to. Called on tab close / app exit.
    /// </summary>
    public void CleanupTermsrvCredentials()
    {
        foreach (var host in _termsrvHosts)
            _deleteTermsrvCredential(host);
        _termsrvHosts.Clear();
    }
}

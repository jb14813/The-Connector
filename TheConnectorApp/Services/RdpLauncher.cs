using System.Diagnostics;

namespace TheConnectorApp.Services;

/// <summary>
/// Handles RDP session launching via mstsc.exe and temporary SUBST drive mapping.
/// </summary>
internal sealed class RdpLauncher
{
    private readonly string _localDataRoot;
    private readonly string _sessionFileSuffix = Guid.NewGuid().ToString("N");
    private readonly Func<IReadOnlyCollection<string>> _getExistingDrives;
    private readonly Func<char, string, bool> _tryMapDrive;
    private readonly Func<string, bool> _tryUnmapDrive;
    private readonly List<string> _tempRdpDrives = new();
    private string? _preparedRdpPath;

    public RdpLauncher()
        : this(AppPaths.LocalDataRoot)
    {
    }

    internal RdpLauncher(string localDataRoot)
        : this(localDataRoot, GetExistingDrives, TryMapSubstDrive, TryUnmapSubstDrive)
    {
    }

    internal RdpLauncher(
        string localDataRoot,
        Func<IReadOnlyCollection<string>> getExistingDrives,
        Func<char, string, bool> tryMapDrive,
        Func<string, bool> tryUnmapDrive)
    {
        _localDataRoot = localDataRoot;
        _getExistingDrives = getExistingDrives;
        _tryMapDrive = tryMapDrive;
        _tryUnmapDrive = tryUnmapDrive;
    }

    internal string? LastLaunchError { get; private set; }
    internal string? LastDriveWarning { get; private set; }

    // ------------------------------------------------------------------
    //  RDP launch
    // ------------------------------------------------------------------

    /// <summary>
    /// Writes a temporary .rdp file and returns a <see cref="ProcessStartInfo"/> ready to launch mstsc.exe.
    /// Returns <see langword="null"/> if preparation fails (see <see cref="LastLaunchError"/>).
    /// The caller is responsible for actually starting the process.
    /// </summary>
    /// <param name="targetIp">Remote host address.</param>
    /// <param name="username">Optional username to embed in the .rdp file.</param>
    /// <param name="desiredWidth">Desired desktop width in pixels.</param>
    /// <param name="desiredHeight">Desired desktop height in pixels.</param>
    /// <param name="smartSizing">Enable smart sizing.</param>
    /// <param name="clipboardEnabled">Redirect clipboard.</param>
    /// <param name="autoReconnect">Enable automatic reconnection.</param>
    /// <param name="mapAllDrives">Redirect all local drives.</param>
    /// <param name="extraFolders">Folders to map as SUBST drives when <paramref name="mapAllDrives"/> is false.</param>
    /// <param name="promptForCredentials">
    /// True writes <c>prompt for credentials:i:1</c> so Windows asks for the login
    /// (prefilled from <paramref name="username"/> when one is given). Used by the
    /// Copy companion's SSO path; aircraft launches leave this false.
    /// </param>
    internal ProcessStartInfo? LaunchMstsc(
        string targetIp,
        string username,
        int desiredWidth,
        int desiredHeight,
        bool smartSizing,
        bool clipboardEnabled,
        bool autoReconnect,
        bool mapAllDrives,
        IReadOnlyList<string> extraFolders,
        bool promptForCredentials = false)
    {
        LastLaunchError = null;
        LastDriveWarning = null;
        _preparedRdpPath = null;

        try
        {
            CleanupTempDrives();

            var tempDir = Path.Combine(_localDataRoot, "rdp");
            Directory.CreateDirectory(tempDir);
            var sanitizedIp = targetIp.Replace(Path.DirectorySeparatorChar, '_')
                                      .Replace(Path.AltDirectorySeparatorChar, '_')
                                      .Replace(':', '_'); // IPv6 colons are invalid in filenames
            // A launcher belongs to one ConnectionContext/tab. Including its
            // stable identity prevents another tab targeting the same host
            // from overwriting this launch file before mstsc.exe reads it.
            var rdpPath = Path.Combine(tempDir, $"connector-{sanitizedIp}-{_sessionFileSuffix}.rdp");

            desiredWidth = Math.Max(640, desiredWidth);
            desiredHeight = Math.Max(480, desiredHeight);
            int smartSizingFlag = smartSizing ? 1 : 0;
            int clipFlag = clipboardEnabled ? 1 : 0;
            int reconnectFlag = autoReconnect ? 1 : 0;

            static string SanitizeRdpValue(string value) =>
                value.Replace("\r", "").Replace("\n", "");

            static string BracketIfIpv6(string ip) =>
                ip.Contains(':') ? $"[{ip}]" : ip;

            var lines = new List<string>
            {
                $"full address:s:{SanitizeRdpValue(BracketIfIpv6(targetIp))}",
                // 2026-09-09 (v7.10.0): 1 makes mstsc show its own credential
                // prompt (the Copy companion's SSO path); 0 is the aircraft
                // behavior, where the TERMSRV credential supplies the login.
                $"prompt for credentials:i:{(promptForCredentials ? 1 : 0)}",
                "authentication level:i:2",
                $"redirectclipboard:i:{clipFlag}",
                "redirectprinters:i:0",
                "redirectcomports:i:0",
                "redirectsmartcards:i:0",
                "screen mode id:i:1",
                "use multimon:i:0",
                $"desktopwidth:i:{desiredWidth}",
                $"desktopheight:i:{desiredHeight}",
                $"smart sizing:i:{smartSizingFlag}",
                "audiocapturemode:i:0",
                "audiomode:i:0",
                "compression:i:1",
                "redirectposdevices:i:0",
                "connection type:i:7",
                $"autoreconnection enabled:i:{reconnectFlag}",
                "drivestoredirect:s:"
            };

            int driveLineIndex = lines.Count - 1;

            if (mapAllDrives)
            {
                lines[driveLineIndex] = "drivestoredirect:s:*";
            }
            else if (extraFolders.Count > 0)
            {
                var mapped = CreateSubstDrives(extraFolders);
                if (mapped.Count > 0)
                {
                    var joined = string.Join(";", mapped.Select(d => $"{d}:"));
                    lines[driveLineIndex] = $"drivestoredirect:s:{joined}";
                }
            }

            if (!string.IsNullOrWhiteSpace(username))
            {
                lines.Add($"username:s:{SanitizeRdpValue(username)}");
            }

            File.WriteAllLines(rdpPath, lines);
            _preparedRdpPath = rdpPath;

            return new ProcessStartInfo
            {
                FileName = "mstsc.exe",
                Arguments = $"\"{rdpPath}\"",
                UseShellExecute = true
            };
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("RDP launch failed", ex);
            LastLaunchError = $"Could not start RDP: {ex.Message}";
            return null;
        }
    }

    internal void CleanupPreparedLaunch()
    {
        var path = _preparedRdpPath;
        _preparedRdpPath = null;
        if (path is null) return;

        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best effort. Startup cleanup retries every connector-owned .rdp file.
        }
    }

    // ------------------------------------------------------------------
    //  SUBST drive mapping
    // ------------------------------------------------------------------

    /// <summary>
    /// Creates temporary SUBST drive mappings for the given folders.
    /// Returns the list of drive letters that were successfully mapped.
    /// </summary>
    internal List<string> CreateSubstDrives(IEnumerable<string> folders)
    {
        LastDriveWarning = null;
        var created = new List<string>();
        var existing = new HashSet<string>(_getExistingDrives(), StringComparer.OrdinalIgnoreCase);
        existing.UnionWith(_tempRdpDrives);

        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                continue;
            }

            if (!TryGetFreeDriveLetter(existing, out var letter))
            {
                LastDriveWarning = "Could not map folder for RDP: no free drive letters are available.";
                break;
            }

            try
            {
                var letterStr = letter.ToString();
                if (!_tryMapDrive(letter, folder))
                {
                    continue;
                }

                created.Add(letterStr);
                existing.Add(letterStr);
            }
            catch
            {
                // ignore and continue to next folder
            }
        }

        // Add new drives without discarding any that survived cleanup
        // (if CleanupTempDrives failed silently for some drives, they're still
        // in _tempRdpDrives and we need to keep tracking them)
        _tempRdpDrives.AddRange(created);
        return created;
    }

    /// <summary>
    /// Removes all temporary SUBST drive mappings created by this instance.
    /// </summary>
    internal void CleanupTempDrives()
    {
        foreach (var drive in _tempRdpDrives.ToList())
        {
            try
            {
                if (_tryUnmapDrive(drive))
                {
                    _tempRdpDrives.Remove(drive);
                }
            }
            catch
            {
                // ignore cleanup failures
            }
        }
    }

    private static bool TryMapSubstDrive(char letter, string folder)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "subst.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add($"{letter}:");
        psi.ArgumentList.Add(folder);
        using var proc = Process.Start(psi);
        bool exited = proc?.WaitForExit(2000) ?? false;

        return (exited && proc!.ExitCode == 0)
            || Directory.Exists($"{letter}:\\");
    }

    private static bool TryUnmapSubstDrive(string drive)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "subst.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add($"{drive}:");
        psi.ArgumentList.Add("/d");
        using var proc = Process.Start(psi);
        bool exited = proc?.WaitForExit(2000) ?? false;

        return (exited && proc!.ExitCode == 0)
            || !Directory.Exists($"{drive}:\\");
    }

    // ------------------------------------------------------------------
    //  Drive enumeration helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Returns a list of currently-mapped drive names (single letter, e.g. "C").
    /// </summary>
    internal static List<string> GetExistingDrives()
    {
        try
        {
            return DriveInfo.GetDrives()
                .Select(d => d.Name.TrimEnd(Path.DirectorySeparatorChar, ':'))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Finds the first unused drive letter, searching from Z down to D.
    /// </summary>
    internal static bool TryGetFreeDriveLetter(HashSet<string> existing, out char letter)
    {
        for (char c = 'Z'; c >= 'D'; c--)
        {
            var name = c.ToString();
            if (!existing.Contains(name))
            {
                letter = c;
                return true;
            }
        }

        letter = '\0';
        return false;
    }
}

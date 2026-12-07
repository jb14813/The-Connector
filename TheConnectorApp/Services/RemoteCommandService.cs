namespace TheConnectorApp.Services;

internal interface IRemoteCommandService
{
    Task<(bool Success, string Error)> RunMainSudoCommandAsync(string password, string command);

    Task<(bool Success, string Error)> RunCcsSudoCommandAsync(
        string username,
        string password,
        string command,
        int localPort,
        bool useSudo = true);
}

internal sealed class RemoteCommandService : IRemoteCommandService
{
    private readonly SshConnectionManager _sshManager;

    public RemoteCommandService(SshConnectionManager sshManager)
    {
        _sshManager = sshManager ?? throw new ArgumentNullException(nameof(sshManager));
    }

    /// <summary>
    /// Runs a sudo command on the main SSH connection using the supplied password.
    /// </summary>
    public async Task<(bool Success, string Error)> RunMainSudoCommandAsync(string password, string command)
    {
        var sudoCmd = BuildSudoShellCommand(command);
        var result = await _sshManager.RunCommandAsync(sudoCmd, password + "\n");
        return (result.Success, result.Error);
    }

    /// <summary>
    /// Runs a command on the CCS host via the local SSH tunnel.
    /// </summary>
    public async Task<(bool Success, string Error)> RunCcsSudoCommandAsync(
        string username, string password, string command, int localPort, bool useSudo = true)
    {
        var shellCmd = useSudo ? BuildSudoShellCommand(command) : BuildShellCommand(command);
        var stdin = useSudo ? password + "\n" : null;
        var result = await _sshManager.RunCommandOnPortAsync(
            "127.0.0.1", localPort, username, password, shellCmd, TimeSpan.FromSeconds(15), stdin);

        if (!result.Success && command.Contains("shutdown", StringComparison.OrdinalIgnoreCase))
        {
            // Treat connection drop during shutdown as success.
            if (result.Error.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
                result.Error.Contains("reset", StringComparison.OrdinalIgnoreCase) ||
                result.Error.Contains("Socket", StringComparison.OrdinalIgnoreCase))
            {
                return (true, string.Empty);
            }
        }

        return (result.Success, result.Error);
    }

    /// <summary>
    /// Formats a command for sudo execution. Password is supplied via stdin, not embedded.
    /// </summary>
    /// <remarks>
    /// SAFETY: <paramref name="command"/> must be a trusted, hardcoded literal.
    /// The escaping only handles double quotes — backticks, <c>$()</c>, and other
    /// shell metacharacters could break out of the <c>sh -c</c> context.
    /// All current call sites pass hardcoded strings so this is safe, but callers
    /// must never pass user-controlled input.
    /// </remarks>
    internal static string BuildSudoShellCommand(string command)
    {
        string escapedCmd = command.Replace("\"", "\\\"");
        string pathPrefix = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        return $"sudo -S -p \"\" sh -c \"{pathPrefix}; {escapedCmd}\"";
    }

    /// <summary>
    /// Formats a command for non-sudo shell execution with a full PATH set.
    /// </summary>
    /// <remarks>
    /// SAFETY: <paramref name="command"/> must be a trusted, hardcoded literal.
    /// The escaping only handles double quotes — backticks, <c>$()</c>, and other
    /// shell metacharacters could break out of the <c>sh -c</c> context.
    /// All current call sites pass hardcoded strings so this is safe, but callers
    /// must never pass user-controlled input.
    /// </remarks>
    internal static string BuildShellCommand(string command)
    {
        string escapedCmd = command.Replace("\"", "\\\"");
        string pathPrefix = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        return $"sh -c \"{pathPrefix}; {escapedCmd}\"";
    }

    /// <summary>
    /// Locates ssh.exe in the default Windows OpenSSH folder or on the local system PATH.
    /// </summary>
    internal static string? GetSshExePath() => GetOpenSshToolPath("ssh.exe");

    internal static string? GetSshKeygenExePath() => GetOpenSshToolPath("ssh-keygen.exe");

    internal static string? GetSshKeyscanExePath() => GetOpenSshToolPath("ssh-keyscan.exe");

    private static string? GetOpenSshToolPath(string exeName)
    {
        return GetOpenSshToolPath(
            exeName,
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetEnvironmentVariable("PATH"),
            File.Exists);
    }

    internal static string? GetOpenSshToolPath(
        string exeName,
        string systemDirectory,
        string? pathValue,
        Func<string, bool> fileExists)
    {
        var defaultPath = Path.Combine(systemDirectory, "OpenSSH", exeName);
        if (fileExists(defaultPath)) return defaultPath;

        return FindOnPath(exeName, pathValue, fileExists);
    }

    /// <summary>
    /// Searches the local system PATH for an executable by name.
    /// </summary>
    internal static string? FindOnPath(string exeName, string? pathValue, Func<string, bool> fileExists)
    {
        var paths = pathValue?.Split(Path.PathSeparator) ?? Array.Empty<string>();
        foreach (var p in paths)
        {
            var directory = NormalizePathEntry(p);
            if (string.IsNullOrWhiteSpace(directory) || IsUncPath(directory)) continue;

            try
            {
                var candidate = Path.Combine(directory, exeName);
                if (fileExists(candidate)) return candidate;
            }
            catch
            {
                // ignore malformed paths
            }
        }
        return null;
    }

    private static string NormalizePathEntry(string path)
    {
        var trimmed = path.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"'
            ? trimmed[1..^1]
            : trimmed;
    }

    private static bool IsUncPath(string path)
    {
        var trimmed = path.Trim();
        return trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
               trimmed.StartsWith("//", StringComparison.Ordinal);
    }
}

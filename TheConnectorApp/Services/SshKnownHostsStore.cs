using System.Diagnostics;

namespace TheConnectorApp.Services;

internal sealed class SshKnownHostsStore
{
    private readonly string _knownHostsPath;
    private readonly string? _sshKeygenPath;

    public static string DefaultKnownHostsPath => Path.Combine(AppPaths.LocalDataRoot, "known_hosts");

    public SshKnownHostsStore()
        : this(null, RemoteCommandService.GetSshKeygenExePath())
    {
    }

    public SshKnownHostsStore(string? knownHostsPath)
        : this(knownHostsPath, RemoteCommandService.GetSshKeygenExePath())
    {
    }

    public SshKnownHostsStore(string? knownHostsPath, string? sshKeygenPath)
    {
        _knownHostsPath = string.IsNullOrWhiteSpace(knownHostsPath)
            ? DefaultKnownHostsPath
            : knownHostsPath;
        _sshKeygenPath = sshKeygenPath;
    }

    public IReadOnlyList<SshKnownHostEntry> Find(string knownHostName)
    {
        if (!File.Exists(_knownHostsPath)) return Array.Empty<SshKnownHostEntry>();

        // A hashed entry may apply to this host without exposing its name, and
        // it may be marked @revoked. Once any hashed entry exists, native
        // ssh-keygen matching must arbitrate the entire lookup; falling back to
        // a visible plaintext match could bypass a hidden revocation.
        var containsHashedEntry = ContainsHashedEntry(_knownHostsPath);
        var plaintext = containsHashedEntry
            ? new List<SshKnownHostEntry>()
            : FindPlaintextEntries(knownHostName);
        if (plaintext.Any(entry => !entry.IsRevoked)) return plaintext;

        if (!string.IsNullOrWhiteSpace(_sshKeygenPath))
        {
            try
            {
                var fromTool = FindWithSshKeygen(knownHostName);
                if (fromTool.Count > 0) return fromTool;
            }
            catch (Exception ex) when (
                ex is IOException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                // App-owned known_hosts files are written in plaintext. If the
                // helper is unavailable, keep shell/SFTP fast paths on the
                // safe plaintext read path instead of blocking launch. Files
                // containing hashed entries deliberately have no such fallback.
            }
        }

        return plaintext;
    }

    private List<SshKnownHostEntry> FindPlaintextEntries(string knownHostName)
    {
        return File.ReadAllLines(_knownHostsPath)
            .Select(SshKnownHostEntry.TryParse)
            .Where(e => e is not null && e.MatchesPlainHost(knownHostName))
            .Cast<SshKnownHostEntry>()
            .ToList();
    }

    public void Replace(SshHostKeyIdentity identity, SshHostKeyPresented key, DateTimeOffset acceptedAt)
    {
        ReplaceAll(identity, new[] { key }, acceptedAt);
    }

    public void ReplaceAll(SshHostKeyIdentity identity, IReadOnlyList<SshHostKeyPresented> keys, DateTimeOffset acceptedAt)
    {
        // 2026-06-02: build and validate the replacement lines BEFORE touching
        // the file. Previously the existing entry was removed first and this
        // empty-check threw afterward, destroying the trusted host key with
        // nothing to replace it (the file is the sole SSH MITM trust anchor).
        // Now a degenerate input is a no-op that leaves known_hosts intact.
        var acceptedLines = keys
            .Where(key => !string.IsNullOrWhiteSpace(key.KeyType) && !string.IsNullOrWhiteSpace(key.Base64Key))
            .DistinctBy(key => (key.KeyType, key.Base64Key))
            .Select(key => $"{identity.KnownHostName} {key.KnownHostsKeyPart} theconnector accepted {acceptedAt:O}")
            .ToArray();

        if (acceptedLines.Length == 0)
            throw new InvalidOperationException("No SSH host keys were available to write.");

        var directory = Path.GetDirectoryName(_knownHostsPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);

        // 2026-06-02: write atomically through a temp copy. The real known_hosts
        // is never mutated in place — a crash/power-loss mid-update can no longer
        // truncate or half-write it. Seed the temp with the current contents,
        // remove the host's old entries from the temp, append the new keys, then
        // swap it in with a single File.Move.
        var tempPath = _knownHostsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (File.Exists(_knownHostsPath))
                File.Copy(_knownHostsPath, tempPath, overwrite: true);
            else
                File.WriteAllText(tempPath, string.Empty);

            if (!string.IsNullOrWhiteSpace(_sshKeygenPath))
            {
                RemoveWithSshKeygen(identity.KnownHostName, tempPath);
            }
            else
            {
                if (ContainsHashedEntry(tempPath))
                    throw new InvalidOperationException("Cannot update hashed known_hosts entries without ssh-keygen.exe.");

                RemovePlaintext(identity.KnownHostName, tempPath);
            }

            File.AppendAllLines(tempPath, acceptedLines);
            File.Move(tempPath, _knownHostsPath, overwrite: true);
        }
        finally
        {
            // On success File.Move consumed the temp; on failure clean it up.
            // ssh-keygen -R also leaves a "<file>.old" backup beside the temp.
            TryDelete(tempPath);
            TryDelete(tempPath + ".old");
        }

        CurrentUserFileAcl.TryApplyToFile(_knownHostsPath, "SSH known_hosts");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup — a leftover .tmp/.old is harmless.
        }
    }

    private List<SshKnownHostEntry> FindWithSshKeygen(string knownHostName)
    {
        var result = RunSshKeygen(TimeSpan.FromSeconds(5), "-F", knownHostName, "-f", _knownHostsPath);
        if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.StandardOutput))
            return new List<SshKnownHostEntry>();

        return result.StandardOutput.Split('\r', '\n')
            .Select(SshKnownHostEntry.TryParse)
            .Where(e => e is not null)
            .Cast<SshKnownHostEntry>()
            .ToList();
    }

    private void RemoveWithSshKeygen(string knownHostName, string filePath)
    {
        var result = RunSshKeygen(TimeSpan.FromSeconds(5), "-R", knownHostName, "-f", filePath);
        if (result.ExitCode != 0)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError)
                ? "ssh-keygen.exe could not remove the existing known_hosts entry."
                : result.StandardError.Trim();
            throw new InvalidOperationException(error);
        }
    }

    private SshKeygenResult RunSshKeygen(TimeSpan timeout, params string[] args)
    {
        var psi = CreateSshKeygenStartInfo(_sshKeygenPath!, args);

        using var process = Process.Start(psi);
        if (process is null) throw new InvalidOperationException("Could not start ssh-keygen.exe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeout))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort cleanup; the caller gets a timeout error either way.
            }

            throw new InvalidOperationException("ssh-keygen.exe timed out while updating known_hosts.");
        }

        try
        {
            Task.WaitAll(new Task[] { stdoutTask, stderrTask }, TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Use whatever data was captured before the process exited.
        }

        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
        return new SshKeygenResult(process.ExitCode, stdout, stderr);
    }

    internal static ProcessStartInfo CreateSshKeygenStartInfo(string sshKeygenPath, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = sshKeygenPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        return psi;
    }

    private void RemovePlaintext(string knownHostName, string filePath)
    {
        var kept = File.ReadAllLines(filePath)
            .Where(line =>
            {
                var entry = SshKnownHostEntry.TryParse(line);
                return entry is null || entry.IsRevoked || !entry.MatchesHostForRemoval(knownHostName);
            })
            .ToArray();

        File.WriteAllLines(filePath, kept);
    }

    private static bool ContainsHashedEntry(string filePath)
    {
        return File.Exists(filePath)
            && File.ReadLines(filePath)
                .Any(HasHashedHostPattern);
    }

    private static bool HasHashedHostPattern(string line)
    {
        var fields = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0 || fields[0].StartsWith("#", StringComparison.Ordinal)) return false;

        var hostFieldIndex = fields[0].StartsWith("@", StringComparison.Ordinal) ? 1 : 0;
        return fields.Length > hostFieldIndex
            && fields[hostFieldIndex].StartsWith("|1|", StringComparison.Ordinal);
    }

    private sealed record SshKeygenResult(int ExitCode, string StandardOutput, string StandardError);
}

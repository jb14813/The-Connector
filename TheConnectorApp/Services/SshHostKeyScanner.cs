using System.Diagnostics;

namespace TheConnectorApp.Services;

internal interface ISshHostKeyScanner
{
    IReadOnlyList<SshHostKeyPresented> Scan(string host, int port);
}

internal sealed class SshHostKeyScanner : ISshHostKeyScanner
{
    private readonly string? _sshKeyscanPath;

    public SshHostKeyScanner(string? sshKeyscanPath = null)
    {
        _sshKeyscanPath = sshKeyscanPath ?? RemoteCommandService.GetSshKeyscanExePath();
    }

    public IReadOnlyList<SshHostKeyPresented> Scan(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(_sshKeyscanPath))
            throw new InvalidOperationException("ssh-keyscan.exe is not available.");

        var psi = CreateStartInfo(_sshKeyscanPath, host, port);

        using var process = Process.Start(psi);
        if (process is null) throw new InvalidOperationException("Could not start ssh-keyscan.exe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(7000))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* best-effort cleanup */ }
            throw new InvalidOperationException("ssh-keyscan.exe timed out.");
        }

        Task.WaitAll(new Task[] { stdoutTask, stderrTask }, TimeSpan.FromSeconds(1));
        var output = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;

        return ParseOutput(output);
    }

    internal static IReadOnlyList<SshHostKeyPresented> ParseOutput(string output)
    {
        var keys = new List<SshHostKeyPresented>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = SshKnownHostEntry.TryParse(line);
            if (entry is null) continue;
            keys.Add(new SshHostKeyPresented(
                entry.KeyType,
                entry.Base64Key,
                FingerprintFromBase64(entry.Base64Key),
                null));
        }

        return keys;
    }

    internal static ProcessStartInfo CreateStartInfo(string sshKeyscanPath, string host, int port)
    {
        var psi = new ProcessStartInfo
        {
            FileName = sshKeyscanPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-T");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(host);
        return psi;
    }

    internal static string FingerprintFromBase64(string base64Key)
    {
        var bytes = Convert.FromBase64String(base64Key);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToBase64String(hash).TrimEnd('=');
    }
}

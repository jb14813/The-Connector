using System.Text.Json;
using System.Security;
using System.Text.RegularExpressions;

namespace TheConnectorApp.NativeShell.Companion;

internal sealed record TerminalInventoryFile(string Path, long Bytes, string Sha256, string Machine, string Origin, string SignerIdentity, string LicenseStatus, string TrustRole);

internal static class TerminalRuntimeInventory
{
    internal static IReadOnlyList<TerminalInventoryFile> Read(ReadOnlyMemory<byte> manifest, string version)
    {
        try
        {
            if (manifest.Length is 0 or > 1048576) throw new SecurityException("Invalid terminal manifest size.");
            using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            Fields(root, "schemaVersion", "connectorVersion", "upstreamCommit", "files");
            if (root.GetProperty("schemaVersion").GetInt32() != 2 || root.GetProperty("connectorVersion").GetString() != version ||
                root.GetProperty("upstreamCommit").GetString() != "5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc")
                throw new SecurityException("Unapproved terminal inventory identity.");
            var files = root.GetProperty("files");
            if (files.GetArrayLength() is 0 or > 4096) throw new SecurityException("Invalid terminal inventory count.");
            var records = new List<TerminalInventoryFile>(); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.EnumerateArray())
            {
                Fields(f, "path", "bytes", "sha256", "machine", "origin", "signerIdentity", "licenseStatus", "trustRole");
                var record = new TerminalInventoryFile(Text(f, "path"), f.GetProperty("bytes").GetInt64(), Text(f, "sha256"), Text(f, "machine"),
                    Text(f, "origin"), Text(f, "signerIdentity"), Text(f, "licenseStatus"), Text(f, "trustRole"));
                RequireSafePath(record.Path);
                if (!paths.Add(record.Path) || record.Bytes < 0 || !Regex.IsMatch(record.Sha256, "\\A[0-9A-Fa-f]{64}\\z") || record.Machine is not ("none" or "x64"))
                    throw new SecurityException("Invalid terminal file record.");
                switch (record.TrustRole)
                {
                    case "connector-owned":
                    case "vendor-signed":
                        if (!Regex.IsMatch(record.SignerIdentity, "\\Asha256:[0-9A-Fa-f]{64}\\z")) throw new SecurityException("Missing exact declared signer leaf.");
                        break;
                    case "hash-only-resource":
                        if (record.Machine != "none" || IsExecutableName(record.Path) || record.SignerIdentity != "not-required")
                            throw new SecurityException("Executable content cannot use resource trust.");
                        break;
                    case "approved-unsigned":
                        if (record.Path != "TerminalThemeHelpers.dll" || record.Bytes != 40960 || record.Machine != "x64" || record.SignerIdentity != "unsigned" ||
                            !record.Sha256.Equals("929DDFB7696BBE75234B2BF2AE1997B05502CC45B263CE53A5D27E7BF23ABD77", StringComparison.OrdinalIgnoreCase) ||
                            record.LicenseStatus != "redistribution-unverified-owner-testing-only") throw new SecurityException("Unapproved unsigned terminal input.");
                        break;
                    default: throw new SecurityException("Unknown terminal trust role.");
                }
                if (record.Path.Equals("runtime-manifest.json", StringComparison.OrdinalIgnoreCase)) throw new SecurityException("Manifest cannot inventory itself.");
                records.Add(record);
            }
            return records;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { throw new SecurityException("Malformed terminal manifest.", e); }
    }

    private static void Fields(JsonElement value, params string[] expected)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!names.Add(field.Name) || !expected.Contains(field.Name, StringComparer.Ordinal)) throw new SecurityException("Unknown or duplicate manifest property.");
        if (names.Count != expected.Length) throw new SecurityException("Missing manifest property.");
    }
    private static string Text(JsonElement value, string name)
    {
        var text = value.GetProperty(name).GetString();
        return string.IsNullOrWhiteSpace(text) ? throw new SecurityException("Empty terminal metadata.") : text;
    }
    private static bool IsExecutableName(string path) => Regex.IsMatch(path, "\\.(exe|dll|com|cmd|bat|ps1|vbs|js|msi|scr|cpl|sys|ocx)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static void RequireSafePath(string path)
    {
        if (Path.IsPathRooted(path) || path.Contains('\\') || path.Any(c => c < 32 || ":*?\"<>|".Contains(c)) ||
            path.Split('/').Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
                Regex.IsMatch(p, "\\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) ||
            Regex.IsMatch(path, "\\.(pdb|lib|obj|ilk|exp|pch|ipch|binlog|zip|7z|tar|gz|nupkg|appx|msix|appxbundle|msixbundle)$", RegexOptions.IgnoreCase))
            throw new SecurityException("Unsafe terminal inventory path.");
    }
}

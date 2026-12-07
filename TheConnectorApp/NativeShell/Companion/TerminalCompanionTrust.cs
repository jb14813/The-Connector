using System.Security;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;

namespace TheConnectorApp.NativeShell.Companion;

internal sealed class TerminalCompanionTrust
{
    internal TrustedCompanionInputs Verify()
    {
        var parentPath = Environment.ProcessPath ?? throw new SecurityException("Missing Connector apphost identity.");
        if (!Path.GetFileName(parentPath).Equals("TheConnector.exe", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetDirectoryName(parentPath)!.TrimEnd('\\').Equals(AppContext.BaseDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new SecurityException("Terminal must be launched by the installed Connector apphost.");
        var root = Path.Combine(Path.GetDirectoryName(parentPath)!, "terminal");
        var manifestPath = Path.Combine(root, "runtime-manifest.json");
        var guards = new TerminalFileGuards();
        try
        {
            guards.Open(parentPath);
            using var parent = ShellAuthenticode.ReadTrustedLeaf(parentPath);
            var source = guards.Open(manifestPath);
            if (source.Length is 0 or > 1048576) throw new SecurityException("Invalid manifest size.");
            var manifest = new byte[checked((int)source.Length)]; source.ReadExactly(manifest);
            TerminalTrustValidation.RequireManifestDigest(TerminalManifestAnchor.ReadFromApphost(parentPath), manifest);
            var version = FileVersionInfo.GetVersionInfo(parentPath).FileVersion ?? throw new SecurityException("Missing apphost version.");
            var records = TerminalRuntimeInventory.Read(manifest, version);
            var executable = records.SingleOrDefault(r => r.Path == "TheConnector.Terminal.exe");
            if (executable is null || executable.TrustRole != "connector-owned" || executable.Machine != "x64")
                throw new SecurityException("No approved Connector-owned companion executable.");
            VerifyFiles(root, manifest, version, parent, guards);
            return new TrustedCompanionInputs(Path.Combine(root, executable.Path), parentPath, guards);
        }
        catch { guards.Dispose(); throw; }
    }

    internal static void VerifyFiles(string root, ReadOnlyMemory<byte> manifest, string version, X509Certificate2 parent, TerminalFileGuards guards)
    {
        root = Path.GetFullPath(root);
        var records = TerminalRuntimeInventory.Read(manifest, version);
        // Acquire every file/directory guard before any content/signature verification.
        var locked = records.Select(record => (Record: record, Stream: guards.Open(Path.Combine(root, record.Path)))).ToArray();
        var declared = records.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new SecurityException("Terminal inventory contains a reparse point.");
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (relative.Equals("runtime-manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (!declared.Contains(relative) || !actual.Add(relative)) throw new SecurityException("Terminal runtime differs from exact inventory.");
            }
        }
        if (actual.Count != declared.Count) throw new SecurityException("Incomplete terminal inventory.");
        foreach (var (record, stream) in locked)
        {
            TerminalTrustValidation.RequireFileHash(stream, record.Bytes, record.Sha256);
            var machine = ReadMachine(stream);
            if (machine != record.Machine) throw new SecurityException("Terminal PE architecture differs from inventory.");
            if (record.TrustRole == "hash-only-resource" && machine != "none") throw new SecurityException("Native content cannot use resource trust.");
            if (record.TrustRole is "connector-owned" or "vendor-signed")
            {
                using var leaf = ShellAuthenticode.ReadTrustedLeaf(Path.Combine(root, record.Path));
                if (!record.SignerIdentity.Equals("sha256:" + Convert.ToHexString(SHA256.HashData(leaf.RawData)), StringComparison.OrdinalIgnoreCase))
                    throw new SecurityException("Terminal signing leaf differs from inventory.");
                if (record.TrustRole == "connector-owned") TerminalTrustValidation.RequireSameLeaf(parent, leaf);
            }
        }
    }

    internal static string ReadMachine(Stream file)
    {
        file.Position = 0;
        try
        {
            using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
            if (file.Length < 2 || reader.ReadUInt16() != 0x5a4d) return "none";
            if (file.Length < 64) throw new SecurityException("Truncated terminal PE.");
            file.Position = 0x3c; var offset = reader.ReadUInt32();
            if (offset > file.Length - 6) throw new SecurityException("Invalid terminal PE offset.");
            file.Position = offset;
            if (reader.ReadUInt32() != 0x4550 || reader.ReadUInt16() != 0x8664) throw new SecurityException("Non-x64 terminal PE.");
            return "x64";
        }
        finally { file.Position = 0; }
    }
}

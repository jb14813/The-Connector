namespace TheConnectorApp.NativeShell.Companion
{
    using System.Security;
    using System.Security.Cryptography;
    using System.Text.Json;

    // Build-only source, never included in TheConnectorApp.csproj. Consumes a
    // reviewed exhaustive role list and reuses actual runtime trust verification.
    public static class ConnectorManifestBuild
    {
        public static void Build(string runtimeRoot, string classification, string version, string publisherImage)
        {
            runtimeRoot = Path.GetFullPath(runtimeRoot);
            using var guards = new TerminalFileGuards();
            guards.Open(publisherImage);
            using var publisher = ShellAuthenticode.ReadTrustedLeaf(publisherImage);
            using var classes = JsonDocument.Parse(guards.Open(classification));
            var files = new List<(string Path, string Role, string Origin, string License, FileStream Stream)>();
            foreach (var item in classes.RootElement.EnumerateArray())
            {
                var names = item.EnumerateObject().Select(p => p.Name).ToArray();
                if (names.Length != 4 || names.Distinct().Count() != 4 || names.Except(new[] { "path", "trustRole", "origin", "licenseStatus" }).Any())
                    throw new SecurityException("Invalid build trust classification.");
                var path = item.GetProperty("path").GetString() ?? throw new SecurityException("Missing classified path.");
                TerminalRuntimeInventory.RequireSafePath(path);
                files.Add((path, item.GetProperty("trustRole").GetString()!, item.GetProperty("origin").GetString()!,
                    item.GetProperty("licenseStatus").GetString()!, guards.Open(Path.Combine(runtimeRoot, path))));
            }
            var records = new List<TerminalInventoryFile>();
            foreach (var file in files)
            {
                string signer;
                if (file.Role == "hash-only-resource") signer = "not-required";
                else if (file.Role == "approved-unsigned") signer = "unsigned";
                else if (file.Role is "connector-owned" or "vendor-signed")
                {
                    using var leaf = ShellAuthenticode.ReadTrustedLeaf(Path.Combine(runtimeRoot, file.Path));
                    if (file.Role == "connector-owned") TerminalTrustValidation.RequireSameLeaf(publisher, leaf);
                    signer = "sha256:" + Convert.ToHexString(SHA256.HashData(leaf.RawData));
                }
                else throw new SecurityException("Unclassified terminal trust role.");
                file.Stream.Position = 0;
                var hash = Convert.ToHexString(SHA256.HashData(file.Stream));
                var machine = TerminalCompanionTrust.ReadMachine(file.Stream);
                records.Add(new(file.Path, file.Stream.Length, hash, machine, file.Origin, signer, file.License, file.Role));
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 2, connectorVersion = version, upstreamCommit = "5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc", files = records
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
            TerminalCompanionTrust.VerifyFiles(runtimeRoot, bytes, version, publisher, guards);
            using var output = new FileStream(Path.Combine(runtimeRoot, "runtime-manifest.json"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            output.Write(bytes); output.Flush(true);
        }

        public static void Verify(string runtimeRoot, string manifestPath, string publisherImage)
        {
            using var guards = new TerminalFileGuards();
            guards.Open(publisherImage);
            using var publisher = ShellAuthenticode.ReadTrustedLeaf(publisherImage);
            var file = guards.Open(manifestPath);
            if (file.Length is 0 or > 1048576) throw new SecurityException("Invalid manifest size.");
            var bytes = new byte[checked((int)file.Length)]; file.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes);
            var version = document.RootElement.GetProperty("connectorVersion").GetString() ?? throw new SecurityException();
            TerminalCompanionTrust.VerifyFiles(runtimeRoot, bytes, version, publisher, guards);
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Reflection;
using TheConnectorApp.NativeShell.Companion;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

public sealed class TerminalCompanionLaunchTests
{
    [Fact]
    public void SameSubjectDifferentLeafIsRejected()
    {
        using var firstKey = RSA.Create(2048);
        using var secondKey = RSA.Create(2048);
        using var first = Certificate(firstKey);
        using var second = Certificate(secondKey);
        Assert.Equal(first.Subject, second.Subject);
        TerminalTrustValidation.RequireSameLeaf(first, first);
        Assert.Throws<SecurityException>(() => TerminalTrustValidation.RequireSameLeaf(first, second));
    }

    [Fact]
    public void ExactManifestBytesMustMatchAnchoredDigest()
    {
        byte[] manifest = "{\"files\":[]}"u8.ToArray();
        var digest = SHA256.HashData(manifest);
        TerminalTrustValidation.RequireManifestDigest(digest, manifest);
        Assert.Throws<SecurityException>(() => TerminalTrustValidation.RequireManifestDigest(digest, "{ \"files\":[]}"u8));
        Assert.Throws<SecurityException>(() => TerminalTrustValidation.RequireManifestDigest(new byte[31], manifest));
    }

    [Fact]
    public void WrongDllHashOrSizeCannotPassValidation()
    {
        using var dll = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        TerminalTrustValidation.RequireFileHash(dll, 4, "9F64A747E1B97F131FABB6B447296C9B6F0201E79FB3C5356E6C77E89B6A806A");
        Assert.Throws<SecurityException>(() => TerminalTrustValidation.RequireFileHash(dll, 4, new string('0', 64)));
        Assert.Throws<SecurityException>(() => TerminalTrustValidation.RequireFileHash(dll, 3, "9F64A747E1B97F131FABB6B447296C9B6F0201E79FB3C5356E6C77E89B6A806A"));
    }

    private static X509Certificate2 Certificate(RSA key) =>
        new CertificateRequest("CN=Same Subject Fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));

    [Fact]
    public void AuthenticodeNativeRequestUsesCacheOnlyUrlRetrieval()
    {
        // Inspect the request constructor used by the actual P/Invoke, not an
        // unrelated constant or an injected WinVerifyTrust implementation.
        var factory = typeof(ShellAuthenticode).GetMethod("CreateVerificationRequest", BindingFlags.Static | BindingFlags.NonPublic)!;
        var file = new IntPtr(1234);
        var request = factory.Invoke(null, new object[] { file })!;
        object Value(string name) => request.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(request)!;
        // Windows SDK WinTrust.h: WTD_CACHE_ONLY_URL_RETRIEVAL, not 0x80
        // (which instead selects chain revocation checking excluding the root).
        Assert.Equal(0x00001000u, (uint)Value("ProviderFlags"));
        Assert.Equal(2u, (uint)Value("UiChoice"));
        Assert.Equal(1u, (uint)Value("StateAction"));
        Assert.Equal(1u, (uint)Value("UnionChoice"));
        Assert.Equal(file, (IntPtr)Value("File"));
    }

    // 2026-09-11 (8.0.0): the pinned nuget-7.0.1.exe fixture lives in the
    // gitignored artifacts folder and is an executable, so the internal source
    // package cannot carry it. The extracted-source test run leaves this trait
    // out, as recorded in docs/compliance/release-identity.json; the repository
    // run keeps it.
    [Trait("Requires", "UntrackedFixture")]
    [Fact]
    public void AuthenticodeReturnsTheActuallyVerifiedSigningLeafAndRejectsTamperedCopy()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "tools", "native-terminal-app", "source.lock.json"))) root = root.Parent;
        Assert.NotNull(root);
        // 2026-09-09: the pinned NuGet fixture sat directly under artifacts/ during
        // the 7.8.0 dependency gate; later releases stage it under a versioned
        // artifact root (artifacts/native-shell-<version>/). Prefer the original
        // path, then search, so the test runs wherever the pinned binary was
        // staged. artifacts/ is gitignored by design, so this is a lookup fix
        // only — the thumbprint and tamper assertions below are unchanged.
        var artifactsRoot = Path.Combine(root.FullName, "artifacts");
        var approved = Path.Combine(artifactsRoot, "nuget-7.0.1.exe");
        if (!File.Exists(approved) && Directory.Exists(artifactsRoot))
        {
            approved = Directory
                .EnumerateFiles(artifactsRoot, "nuget-7.0.1.exe", SearchOption.AllDirectories)
                .FirstOrDefault() ?? approved;
        }

        Assert.True(File.Exists(approved), $"Pinned NuGet fixture 'nuget-7.0.1.exe' was not found under {artifactsRoot}.");
        using var signer = ShellAuthenticode.ReadTrustedLeaf(approved);
        Assert.Equal("3F56A45111684D454E231CFDC4DA5C8D370F9816", signer.Thumbprint);
        var altered = Path.Combine(Path.GetTempPath(), "connector-signature-" + Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(approved, altered);
        try
        {
            using (var file = File.Open(altered, FileMode.Open, FileAccess.Write)) { file.Position = 4096; file.WriteByte(0x42); }
            Assert.Throws<SecurityException>(() => ShellAuthenticode.ReadTrustedLeaf(altered));
        }
        finally { File.Delete(altered); }
    }

    [Theory]
    [InlineData(1, "hash-only-resource", "data.json", "none", "not-required")]
    [InlineData(2, "unknown", "data.json", "none", "unsigned")]
    [InlineData(2, "", "data.json", "none", "unsigned")]
    [InlineData(2, "hash-only-resource", "library.dll", "x64", "not-required")]
    [InlineData(2, "hash-only-resource", "startup.cmd", "none", "not-required")]
    [InlineData(2, "approved-unsigned", "other.dll", "x64", "unsigned")]
    [InlineData(2, "connector-owned", "owned.dll", "x64", "unsigned")]
    [InlineData(2, "vendor-signed", "vendor.dll", "x64", "unsigned")]
    [InlineData(2, "hash-only-resource", "../outside.json", "none", "not-required")]
    [InlineData(2, "hash-only-resource", "safe.json:stream", "none", "not-required")]
    [InlineData(2, "hash-only-resource", "data.json", "none", "unsigned")]
    public void InventoryNeverInfersOrWeakensAnExplicitTrustRole(int schema, string role, string path, string machine, string signer)
    {
        var manifest = Inventory(schema, role, path, machine, signer);
        Assert.Throws<SecurityException>(() => TerminalRuntimeInventory.Read(manifest, "7.9.0.2"));
    }

    [Fact]
    public void InventoryAcceptsExplicitResourceButRejectsDuplicatePathsAndWrongVersion()
    {
        var manifest = Inventory(2, "hash-only-resource", "data.json", "none", "not-required");
        Assert.Single(TerminalRuntimeInventory.Read(manifest, "7.9.0.2"));
        Assert.Throws<SecurityException>(() => TerminalRuntimeInventory.Read(manifest, "7.9.0.3"));
        var text = Encoding.UTF8.GetString(manifest);
        using var document = JsonDocument.Parse(manifest);
        var entry = document.RootElement.GetProperty("files")[0].GetRawText();
        var duplicate = Encoding.UTF8.GetBytes(text.Replace(entry, entry + "," + entry.Replace("data.json", "DATA.JSON")));
        Assert.Throws<SecurityException>(() => TerminalRuntimeInventory.Read(duplicate, "7.9.0.2"));
    }

    private static byte[] Inventory(int schema, string role, string path, string machine, string signer) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schemaVersion = schema, connectorVersion = "7.9.0.2", upstreamCommit = "5a830b2bf7c053d5c7ac22208fe5a346cb5dd3dc",
        files = new[] { new { path, bytes = 4, sha256 = "9F64A747E1B97F131FABB6B447296C9B6F0201E79FB3C5356E6C77E89B6A806A", machine,
            origin = "test fixture", signerIdentity = signer, licenseStatus = "fixture", trustRole = role } }
    });

    [Fact]
    public void ExactGuardedInventoryRejectsExtraFileAndPeDisguisedAsData()
    {
        var root = Path.Combine(Path.GetTempPath(), "connector-inventory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var key = RSA.Create(2048); using var certificate = Certificate(key);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "data.json"), new byte[] { 1, 2, 3, 4 });
            var manifest = Inventory(2, "hash-only-resource", "data.json", "none", "not-required");
            using (var guards = new TerminalFileGuards()) TerminalCompanionTrust.VerifyFiles(root, manifest, "7.9.0.2", certificate, guards);
            File.WriteAllText(Path.Combine(root, "extra.dll"), "not inventoried");
            using (var guards = new TerminalFileGuards()) Assert.Throws<SecurityException>(() => TerminalCompanionTrust.VerifyFiles(root, manifest, "7.9.0.2", certificate, guards));
            File.Delete(Path.Combine(root, "extra.dll"));
            byte[] disguised = { 0x4d, 0x5a, 0, 0 };
            File.WriteAllBytes(Path.Combine(root, "data.json"), disguised);
            var text = Encoding.UTF8.GetString(manifest).Replace("9F64A747E1B97F131FABB6B447296C9B6F0201E79FB3C5356E6C77E89B6A806A", Convert.ToHexString(SHA256.HashData(disguised)));
            using (var guards = new TerminalFileGuards()) Assert.Throws<SecurityException>(() => TerminalCompanionTrust.VerifyFiles(root, Encoding.UTF8.GetBytes(text), "7.9.0.2", certificate, guards));
        }
        finally { Directory.Delete(root, true); }
    }
}

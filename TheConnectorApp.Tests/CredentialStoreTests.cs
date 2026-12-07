using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TheConnectorApp.Tests;

// Credential tests mutate a process-global prefix — serialize them to avoid
// interleaving with other test classes that also touch CredentialStore.
[Collection("CredentialStore")]
public class CredentialStoreTests : IDisposable
{
    private readonly IDisposable _testScope = CredentialStore.UsePrefix($"TheConnector-Test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        // Clean up test credentials from Windows Credential Manager BEFORE restoring prefix
        CleanupTestCredential(CredentialStore.TargetMain);
        CleanupTestCredential(CredentialStore.TargetCcs);
        CleanupTestCredential(CredentialStore.TargetRdp);
        CleanupTestCredential(CredentialStore.TargetQuickbase);
        CleanupTestCredential(CredentialStore.TargetAssetPanda);
        CleanupTestCredential(CredentialStore.TargetVnc);
        _testScope.Dispose();
    }

    private static void CleanupTestCredential(string target)
    {
        try { CredentialStore.DeleteCredential(target); } catch { }
    }

    [Fact]
    public void SaveMain_LoadMain_RoundTrip()
    {
        CredentialStore.SaveMain("test-main@example.com", "Secret!123");
        var loaded = CredentialStore.LoadMain();

        Assert.NotNull(loaded);
        Assert.Equal("test-main@example.com", loaded!.Value.Username);
        Assert.Equal("Secret!123", loaded.Value.Password);
    }

    [Fact]
    public void SaveCcs_LoadCcs_RoundTrip()
    {
        CredentialStore.SaveCcs("test-ccs@example.com", "CcsP@ss!");
        var loaded = CredentialStore.LoadCcs();

        Assert.NotNull(loaded);
        Assert.Equal("test-ccs@example.com", loaded!.Value.Username);
        Assert.Equal("CcsP@ss!", loaded.Value.Password);
    }

    [Fact]
    public void SaveRdp_LoadRdp_RoundTrip()
    {
        CredentialStore.SaveRdp("test-rdp@example.com", "RdpP@ss!");
        var loaded = CredentialStore.LoadRdp();

        Assert.NotNull(loaded);
        Assert.Equal("test-rdp@example.com", loaded!.Value.Username);
        Assert.Equal("RdpP@ss!", loaded.Value.Password);
    }

    [Fact]
    public void SaveQuickbase_LoadQuickbase_RoundTrip()
    {
        CredentialStore.SaveQuickbase("test-qb@example.com", "QbP@ss!");
        var loaded = CredentialStore.LoadQuickbase();

        Assert.NotNull(loaded);
        Assert.Equal("test-qb@example.com", loaded!.Value.Username);
        Assert.Equal("QbP@ss!", loaded.Value.Password);
    }

    [Fact]
    public void SaveAssetPanda_LoadAssetPanda_RoundTrip()
    {
        CredentialStore.SaveAssetPanda("test-ap@example.com", "ApP@ss!");
        var loaded = CredentialStore.LoadAssetPanda();

        Assert.NotNull(loaded);
        Assert.Equal("test-ap@example.com", loaded!.Value.Username);
        Assert.Equal("ApP@ss!", loaded.Value.Password);
    }

    [Fact]
    public void SaveVnc_LoadVncPassword_RoundTrip()
    {
        CredentialStore.SaveVnc("MySecret");
        var loaded = CredentialStore.LoadVncPassword();

        Assert.NotNull(loaded);
        Assert.Equal("MySecret", loaded);
    }

    [Fact]
    public void LoadVncPassword_NothingSaved_ReturnsNull()
    {
        var loaded = CredentialStore.LoadVncPassword();
        Assert.Null(loaded);
    }

    [Fact]
    public void Save_Overwrite_ReturnsLatestValue()
    {
        CredentialStore.SaveMain("first@example.com", "FirstPass");
        CredentialStore.SaveMain("second@example.com", "SecondPass");
        var loaded = CredentialStore.LoadMain();

        Assert.NotNull(loaded);
        Assert.Equal("second@example.com", loaded!.Value.Username);
        Assert.Equal("SecondPass", loaded.Value.Password);
    }

    [Fact]
    public void Save_SpecialCharacters_PreservedInPassword()
    {
        const string specialPass = "p@$$w0rd!#%&*()_日本語";
        CredentialStore.SaveMain("test-special@example.com", specialPass);
        var loaded = CredentialStore.LoadMain();

        Assert.NotNull(loaded);
        Assert.Equal(specialPass, loaded!.Value.Password);
    }

    [Fact]
    public void MigrateFromFile_MigratesAndDeletesFile()
    {
        var root = Directory.CreateTempSubdirectory("tc-credential-migration-");
        try
        {
            var path = Path.Combine(root.FullName, "current", "credentials.json");
            var legacyPath = Path.Combine(root.FullName, "legacy", "credentials.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var payload = new
            {
                Main = new { Username = "migrate-main@test.com", Password = CredentialStore.Protect("MigratePass1") },
                Ccs = new { Username = "migrate-ccs@test.com", Password = CredentialStore.Protect("MigratePass2") },
                Rdp = (object?)null,
                Quickbase = (object?)null,
                AssetPanda = (object?)null
            };
            File.WriteAllText(path, JsonSerializer.Serialize(payload), Encoding.UTF8);
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            var legacyPayload = new
            {
                Main = new { Username = "should-not-win@test.com", Password = CredentialStore.Protect("WrongPass") },
                Ccs = (object?)null,
                Rdp = (object?)null,
                Quickbase = (object?)null,
                AssetPanda = (object?)null
            };
            File.WriteAllText(legacyPath, JsonSerializer.Serialize(legacyPayload), Encoding.UTF8);

            CredentialStore.MigrateFromFile(path, legacyPath);

            Assert.False(File.Exists(path));
            Assert.False(File.Exists(legacyPath));

            var main = CredentialStore.LoadMain();
            Assert.NotNull(main);
            Assert.Equal("migrate-main@test.com", main!.Value.Username);
            Assert.Equal("MigratePass1", main.Value.Password);

            var ccs = CredentialStore.LoadCcs();
            Assert.NotNull(ccs);
            Assert.Equal("migrate-ccs@test.com", ccs!.Value.Username);
            Assert.Equal("MigratePass2", ccs.Value.Password);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void MigrateFromFile_CurrentMissing_MigratesLegacyPath()
    {
        var root = Directory.CreateTempSubdirectory("tc-credential-migration-");
        try
        {
            var path = Path.Combine(root.FullName, "current", "credentials.json");
            var legacyPath = Path.Combine(root.FullName, "legacy", "credentials.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            var payload = new
            {
                Main = new { Username = "legacy-main@test.com", Password = CredentialStore.Protect("LegacyPass1") },
                Ccs = (object?)null,
                Rdp = (object?)null,
                Quickbase = (object?)null,
                AssetPanda = (object?)null
            };
            File.WriteAllText(legacyPath, JsonSerializer.Serialize(payload), Encoding.UTF8);

            CredentialStore.MigrateFromFile(path, legacyPath);

            Assert.False(File.Exists(path));
            Assert.False(File.Exists(legacyPath));
            var main = Assert.IsType<(string Username, string Password)>(CredentialStore.LoadMain());
            Assert.Equal("legacy-main@test.com", main.Username);
            Assert.Equal("LegacyPass1", main.Password);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("unrecoverable@test.com", "not-valid-base64", false)]
    [InlineData("", "not-valid-base64", false)]
    [InlineData("incomplete@test.com", "", false)]
    [InlineData("legacy-unrecoverable@test.com", "not-valid-base64", true)]
    public void MigrateFromFile_InvalidCredential_PreservesSourceFile(
        string username,
        string password,
        bool useLegacyPath)
    {
        var root = Directory.CreateTempSubdirectory("tc-credential-migration-");
        try
        {
            var path = Path.Combine(root.FullName, "current", "credentials.json");
            var legacyPath = Path.Combine(root.FullName, "legacy", "credentials.json");
            var sourcePath = useLegacyPath ? legacyPath : path;
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            var payload = new
            {
                Main = new { Username = username, Password = password },
                Ccs = (object?)null,
                Rdp = (object?)null,
                Quickbase = (object?)null,
                AssetPanda = (object?)null
            };
            File.WriteAllText(sourcePath, JsonSerializer.Serialize(payload), Encoding.UTF8);
            var originalBytes = File.ReadAllBytes(sourcePath);

            CredentialStore.MigrateFromFile(path, legacyPath);

            Assert.True(File.Exists(sourcePath));
            Assert.Equal(originalBytes, File.ReadAllBytes(sourcePath));
            Assert.False(File.Exists(useLegacyPath ? path : legacyPath));
            Assert.Null(CredentialStore.LoadMain());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void MigrateFromFile_MixedValidAndInvalidEntries_MigratesValidAndPreservesSource()
    {
        var root = Directory.CreateTempSubdirectory("tc-credential-migration-");
        try
        {
            var path = Path.Combine(root.FullName, "current", "credentials.json");
            var legacyPath = Path.Combine(root.FullName, "legacy", "credentials.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var payload = new
            {
                Main = new { Username = "unrecoverable@test.com", Password = "not-valid-base64" },
                Ccs = new { Username = "valid-ccs@test.com", Password = CredentialStore.Protect("ValidCcsPass") },
                Rdp = (object?)null,
                Quickbase = (object?)null,
                AssetPanda = (object?)null
            };
            File.WriteAllText(path, JsonSerializer.Serialize(payload), Encoding.UTF8);
            var originalBytes = File.ReadAllBytes(path);

            CredentialStore.MigrateFromFile(path, legacyPath);

            Assert.True(File.Exists(path));
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.Null(CredentialStore.LoadMain());
            var ccs = Assert.IsType<(string Username, string Password)>(CredentialStore.LoadCcs());
            Assert.Equal("valid-ccs@test.com", ccs.Username);
            Assert.Equal("ValidCcsPass", ccs.Password);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void MigrateFromFile_NoFile_IsNoOp()
    {
        var root = Directory.CreateTempSubdirectory("tc-credential-migration-");
        try
        {
            var path = Path.Combine(root.FullName, "current", "credentials.json");
            var legacyPath = Path.Combine(root.FullName, "legacy", "credentials.json");

            CredentialStore.MigrateFromFile(path, legacyPath);

            Assert.False(File.Exists(path));
            Assert.False(File.Exists(legacyPath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    // ── Credential deletion tests ─────────────────────────────────

    [Fact]
    public void DeleteCredential_RemovesSavedMain()
    {
        CredentialStore.SaveMain("user", "pass");
        Assert.NotNull(CredentialStore.LoadMain());

        CredentialStore.DeleteCredential(CredentialStore.TargetMain);

        Assert.Null(CredentialStore.LoadMain());
    }

    [Fact]
    public void DeleteCredential_RemovesSavedCcs()
    {
        CredentialStore.SaveCcs("ccsuser", "ccspass");
        Assert.NotNull(CredentialStore.LoadCcs());

        CredentialStore.DeleteCredential(CredentialStore.TargetCcs);

        Assert.Null(CredentialStore.LoadCcs());
    }

    [Fact]
    public void DeleteCredential_RemovesSavedQuickbase()
    {
        CredentialStore.SaveQuickbase("qbuser", "qbpass");
        Assert.NotNull(CredentialStore.LoadQuickbase());

        CredentialStore.DeleteCredential(CredentialStore.TargetQuickbase);

        Assert.Null(CredentialStore.LoadQuickbase());
    }

    [Fact]
    public void DeleteCredential_NonExistent_DoesNotThrow()
    {
        // Deleting a credential that doesn't exist should not throw
        CredentialStore.DeleteCredential(CredentialStore.TargetMain);
    }
}

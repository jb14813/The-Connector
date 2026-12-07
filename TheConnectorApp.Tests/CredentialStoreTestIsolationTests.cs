using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

namespace TheConnectorApp.Tests;

[Collection("CredentialStore")]
public sealed class CredentialStoreTestIsolationTests
{
    [Fact]
    public void ShellFixture_UsesUniqueEmptyPath_AndRestoresPreviousSyntheticOverride()
    {
        var original = CredentialStore.RdpTermsrvTargetsPathOverrideForTest;
        var testRoot = Directory.CreateTempSubdirectory("tc-rdp-fixture-test-");
        var syntheticPrevious = Path.Combine(testRoot.FullName, "previous.json");
        CredentialStore.RdpTermsrvTargetsPathOverrideForTest = syntheticPrevious;
        try
        {
            string? outerPath;
            using (new IsolatedRdpTrackingFixture())
            {
                outerPath = CredentialStore.RdpTermsrvTargetsPathOverrideForTest;
                Assert.False(string.IsNullOrWhiteSpace(outerPath));
                Assert.NotEqual(syntheticPrevious, outerPath);
                Assert.True(Directory.Exists(Path.GetDirectoryName(outerPath)));
                Assert.False(File.Exists(outerPath));
                Assert.Empty(CredentialStore.LoadTrackedRdpHosts());
                using (new IsolatedRdpTrackingFixture())
                {
                    var innerPath = CredentialStore.RdpTermsrvTargetsPathOverrideForTest;
                    Assert.NotEqual(outerPath, innerPath);
                    Assert.False(File.Exists(innerPath));
                    // File-only tracking, never a Credential Manager write or delete.
                    CredentialStore.TrackRdpHost("192.0.2.250");
                    Assert.Equal(["192.0.2.250"], CredentialStore.LoadTrackedRdpHosts());
                }
                Assert.Equal(outerPath, CredentialStore.RdpTermsrvTargetsPathOverrideForTest);
                Assert.Empty(CredentialStore.LoadTrackedRdpHosts());
            }
            Assert.Equal(syntheticPrevious, CredentialStore.RdpTermsrvTargetsPathOverrideForTest);
            Assert.False(Directory.Exists(Path.GetDirectoryName(outerPath)));
        }
        finally
        {
            CredentialStore.RdpTermsrvTargetsPathOverrideForTest = original;
            testRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void CredentialCollection_DisablesParallelizationWithOtherCollections()
    {
        var definition = typeof(CredentialStoreTestIsolationTests).Assembly.GetTypes()
            .SingleOrDefault(type => type.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType == typeof(CollectionDefinitionAttribute) &&
                Equals(attribute.ConstructorArguments[0].Value, "CredentialStore")))
            ?.GetCustomAttribute<CollectionDefinitionAttribute>();
        Assert.NotNull(definition);
        Assert.True(definition!.DisableParallelization);
    }

    [Theory]
    [InlineData(typeof(Form1FleetIntegrationTests))]
    [InlineData(typeof(NativeShell.ShellWindowTests))]
    [InlineData(typeof(RemoteCommandButtonFocusTests))]
    public void RealShellTestClass_UsesExclusiveCollectionAndTrackingFixture(Type testClass)
    {
        var collection = testClass.GetCustomAttributesData()
            .SingleOrDefault(attribute => attribute.AttributeType == typeof(CollectionAttribute));
        Assert.Equal("CredentialStore", collection?.ConstructorArguments[0].Value);
        Assert.Contains(testClass.GetInterfaces(), contract =>
            contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IClassFixture<>) &&
            contract.GenericTypeArguments.Single() == typeof(IsolatedRdpTrackingFixture));
    }
}

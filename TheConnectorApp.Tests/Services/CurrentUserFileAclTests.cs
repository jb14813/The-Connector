using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Security.AccessControl;
using System.Security.Principal;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessHandleTrackingTestCollection
{
    public const string Name = "ProcessHandleTracking";
}

[Collection(ProcessHandleTrackingTestCollection.Name)]
public class CurrentUserFileAclTests
{
    [Fact]
    public void BuildFileSecurity_ProtectsAclAndAllowsOnlyExpectedPrincipals()
    {
        var userSid = new SecurityIdentifier("S-1-5-21-111111111-222222222-333333333-1001");

        var security = CurrentUserFileAcl.BuildFileSecurity(userSid);

        AssertRestrictedToExpectedPrincipals(security, userSid);
    }

    [Fact]
    public void TryApplyToFile_ExistingFile_WritesExactRestrictedAclWithoutChangingContents()
    {
        var testRoot = Directory.CreateTempSubdirectory("tc-current-user-acl-");
        try
        {
            var path = Path.Combine(testRoot.FullName, "secret.txt");
            File.WriteAllText(path, "secret contents");
            using var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            Assert.NotNull(userSid);

            CurrentUserFileAcl.TryApplyToFile(path, "test secret");

            var security = FileSystemAclExtensions.GetAccessControl(new FileInfo(path));
            AssertRestrictedToExpectedPrincipals(security, userSid);
            Assert.Equal("secret contents", File.ReadAllText(path));
        }
        finally
        {
            testRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryApplyToFile_MissingFile_SwallowsExpectedFilesystemFailure()
    {
        var testRoot = Directory.CreateTempSubdirectory("tc-current-user-acl-");
        try
        {
            var path = Path.Combine(testRoot.FullName, "missing.txt");
            Assert.True(Directory.Exists(testRoot.FullName));
            Assert.False(File.Exists(path));

            var error = Record.Exception(() =>
                CurrentUserFileAcl.TryApplyToFile(path, "missing test file"));

            Assert.Null(error);
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.EnumerateFileSystemEntries(testRoot.FullName));
        }
        finally
        {
            testRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryApplyToFile_RepeatedCalls_DoNotRetainWindowsIdentityHandles()
    {
        var testRoot = Directory.CreateTempSubdirectory("tc-current-user-acl-");
        var noGcRegionStarted = false;
        try
        {
            var path = Path.Combine(testRoot.FullName, "secret.txt");
            File.WriteAllText(path, "secret contents");

            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var currentProcess = Process.GetCurrentProcess();
            noGcRegionStarted = GC.TryStartNoGCRegion(16 * 1024 * 1024);
            Assert.True(noGcRegionStarted);

            for (var i = 0; i < 4; i++)
                CurrentUserFileAcl.TryApplyToFile(path, "test secret");

            currentProcess.Refresh();
            var handlesBefore = currentProcess.HandleCount;

            for (var i = 0; i < 32; i++)
                CurrentUserFileAcl.TryApplyToFile(path, "test secret");

            currentProcess.Refresh();
            var netHandleChange = currentProcess.HandleCount - handlesBefore;
            Assert.True(
                netHandleChange <= 4,
                $"Expected no more than four retained handles, but the process gained {netHandleChange}.");
        }
        finally
        {
            if (noGcRegionStarted && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
                GC.EndNoGCRegion();
            testRoot.Delete(recursive: true);
        }
    }

    private static void AssertRestrictedToExpectedPrincipals(
        FileSecurity security,
        SecurityIdentifier userSid)
    {
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(userSid, security.GetOwner(typeof(SecurityIdentifier)));

        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();

        var expectedSids = new[]
        {
            userSid,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        Assert.Equal(
            expectedSids.Select(sid => sid.Value)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal),
            rules.Select(rule => ((SecurityIdentifier)rule.IdentityReference).Value)
                .OrderBy(value => value, StringComparer.Ordinal));

        Assert.All(
            rules,
            rule =>
            {
                Assert.False(rule.IsInherited);
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
                Assert.Equal(InheritanceFlags.None, rule.InheritanceFlags);
                Assert.Equal(PropagationFlags.None, rule.PropagationFlags);
            });
    }
}

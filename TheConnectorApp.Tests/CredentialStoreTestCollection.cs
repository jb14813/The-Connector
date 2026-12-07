using System;
using System.IO;
using Xunit;

namespace TheConnectorApp.Tests;

// CredentialStore's target prefix and RDP tracking override are process-global.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CredentialStoreTestCollection
{
    public const string Name = "CredentialStore";
}

// A real Form1 constructor runs startup cleanup. Give each shell-test class an
// empty private tracking file so cleanup never discovers the user's TERMSRV hosts.
public sealed class IsolatedRdpTrackingFixture : IDisposable
{
    private readonly string? _previousPath;
    private readonly DirectoryInfo _tempRoot;
    private bool _disposed;

    public IsolatedRdpTrackingFixture()
    {
        _previousPath = CredentialStore.RdpTermsrvTargetsPathOverrideForTest;
        _tempRoot = Directory.CreateTempSubdirectory("tc-shell-rdp-tracking-");
        CredentialStore.RdpTermsrvTargetsPathOverrideForTest = Path.Combine(_tempRoot.FullName, "targets.json");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CredentialStore.RdpTermsrvTargetsPathOverrideForTest = _previousPath;
        _tempRoot.Delete(recursive: true);
    }
}

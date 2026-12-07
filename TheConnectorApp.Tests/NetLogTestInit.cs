using System.Runtime.CompilerServices;
using TheConnectorApp.Services;

namespace TheConnectorApp.Tests;

/// <summary>
/// Fires once per test assembly load, before any test runs. Silences the
/// production NetLog static so test runs can't lazy-init its writers at
/// %LOCALAPPDATA%\TheConnector\logs\*.log and pollute the user's live logs.
///
/// The individual NetLogWriter instances created inside NetLogWriterTests
/// are unaffected — they target a test-owned temp directory.
/// </summary>
internal static class NetLogTestInit
{
    [ModuleInitializer]
    internal static void Init()
    {
        NetLog.DisableForTesting();
    }
}

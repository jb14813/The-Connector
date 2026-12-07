using System.Security;
using System.Security.Cryptography;

namespace TheConnectorApp.NativeShell.Companion;

// TEST EXECUTABLE ONLY. Uses recorded fixture bytes, never a production switch.
internal sealed class TerminalCompanionTrust
{
    internal TrustedCompanionInputs Verify()
    {
        var fixture = Path.GetFullPath(Environment.GetCommandLineArgs()[1]);
        var guards = new TerminalFileGuards();
        try
        {
            var file = guards.Open(fixture);
            var recorded = File.ReadAllText(fixture + ".sha256").Trim();
            TerminalTrustValidation.RequireFileHash(file, file.Length, recorded);
            var parent = Environment.ProcessPath ?? throw new SecurityException();
            guards.Open(parent);
            return new TrustedCompanionInputs(fixture, parent, guards);
        }
        catch { guards.Dispose(); throw; }
    }
}

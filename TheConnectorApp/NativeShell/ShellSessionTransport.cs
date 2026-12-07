namespace TheConnectorApp.NativeShell;

internal interface IShellChannel : IDisposable
{
    Stream Stream { get; }
    void Resize(int columns, int rows);
}

// Only the transport owner consumes this capture. UI code receives ShellSession,
// never a client, credentials, factory, or a raw channel.
internal sealed record ShellTransportCapture(SshTransportIdentity Identity,
    Func<int, int, IShellChannel> Open, Func<Action, bool> UseIfCurrent);

internal interface IShellSessionSource
{
    event Action? ShellTransportInvalidated;
    bool TryCaptureShellTransport(out ShellTransportCapture? capture);
}

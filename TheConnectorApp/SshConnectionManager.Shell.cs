using Renci.SshNet;
using TheConnectorApp.NativeShell;

namespace TheConnectorApp;

internal sealed partial class SshConnectionManager : IShellSessionSource
{
    private long _transportGeneration;
    public event Action? ShellTransportInvalidated;

    public bool TryCaptureShellTransport(out ShellTransportCapture? capture)
    {
        lock (_clientLock)
        {
            capture = null;
            if (_client?.IsConnected != true) return false;
            var client = _client;
            var identity = new SshTransportIdentity(_transportGeneration);
            capture = new ShellTransportCapture(identity,
                (columns, rows) => new OwnedShellChannel(client.CreateShellStream(
                    "xterm-256color", checked((uint)columns), checked((uint)rows), 0, 0, 4096)),
                action =>
                {
                    lock (_clientLock)
                    {
                        if (_client != client || _transportGeneration != identity.Generation || !client.IsConnected)
                            return false;
                        action();
                        return true;
                    }
                });
            return true;
        }
    }

    private sealed class OwnedShellChannel(ShellStream stream) : IShellChannel
    {
        public Stream Stream => stream;
        public void Resize(int columns, int rows) =>
            stream.ChangeWindowSize(checked((uint)columns), checked((uint)rows), 0, 0);
        public void Dispose() => stream.Dispose();
    }
}

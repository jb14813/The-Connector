using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;

namespace TheConnectorApp.NativeShell.Companion;

internal sealed class ShellPipe : IDisposable
{
    private readonly NamedPipeServerStream stream;
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool authenticated;
    private int disposed, reading;
    internal bool IsAuthenticated => authenticated && Volatile.Read(ref disposed) == 0;
    internal Guid LaunchId { get; }
    internal string Name { get; }
    internal Task Completion => completion.Task;
    private ShellPipe(NamedPipeServerStream stream, string name, Guid launchId) { this.stream = stream; Name = name; LaunchId = launchId; }

    internal static ShellPipe Create(Guid launchId)
    {
        var sid = CurrentLogonSid();
        var name = "TheConnector.Terminal." + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"D:P(A;;GA;;;{sid})", 1, out var descriptor, out _)) throw Error();
        try
        {
            var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateNamedPipeW("\\\\.\\pipe\\" + name, 0x40080003, 8, 1, 8192, 8192, 0, ref security);
            // duplex, OVERLAPPED, FIRST_PIPE_INSTANCE; byte mode, REJECT_REMOTE_CLIENTS.
            if (handle.IsInvalid) { handle.Dispose(); throw Error(); }
            try { return new(new NamedPipeServerStream(PipeDirection.InOut, true, false, handle), name, launchId); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    internal async Task AuthenticateAsync(SafeProcessHandle child, long childCreation, Guid contextId, CancellationToken cancellationToken)
    {
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(10));
                await stream.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            }
            if (!GetNamedPipeClientProcessId(stream.SafePipeHandle, out var peer)) throw Error();
            ShellCompanionProcess.Native.RequireLiveIdentity(child, childCreation, peer);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(5));
            var hello = await ShellWire.ReadFrameAsync(stream, handshake.Token).ConfigureAwait(false);
            if (hello.Header.Kind != ShellFrameKind.ClientHello || hello.Header.LaunchId != LaunchId)
                throw new SecurityException("Unexpected terminal handshake.");
            ShellCompanionProcess.Native.RequireLiveIdentity(child, childCreation, peer);
            var payload = new byte[16]; contextId.TryWriteBytes(payload, bigEndian: true, out _);
            await ShellWire.WriteFrameAsync(stream, new(ShellFrameKind.ServerWelcome, 16, LaunchId, Guid.Empty, 0, 0, 0, 0), payload, handshake.Token).ConfigureAwait(false);
            authenticated = true;
        }
        catch { Dispose(); throw; }
    }

    internal async Task<ShellFrame> ReadAsync(CancellationToken cancellationToken)
    {
        if (!IsAuthenticated) throw new SecurityException("Terminal pipe is not authenticated.");
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("Only one terminal reader is allowed.");
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            var frame = await ShellWire.ReadFrameAsync(stream, linked.Token).ConfigureAwait(false);
            if (frame.Header.LaunchId != LaunchId || frame.Header.Kind is not (ShellFrameKind.OpenRequest or ShellFrameKind.InputText or
                ShellFrameKind.Resize or ShellFrameKind.CloseSession or ShellFrameKind.CancelOpen or ShellFrameKind.OutputConsumed))
                throw new InvalidDataException("Invalid native terminal frame direction or identity.");
            return frame;
        }
        catch { Dispose(); throw; }
        finally { Volatile.Write(ref reading, 0); }
    }

    internal async Task WriteAsync(ShellFrameHeader header, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (!IsAuthenticated) throw new SecurityException("Terminal pipe is not authenticated.");
        if (header.LaunchId != LaunchId || header.Kind is not (ShellFrameKind.Availability or ShellFrameKind.PresentWindow or
            ShellFrameKind.OpenResult or ShellFrameKind.SessionReady or ShellFrameKind.SessionEnded or ShellFrameKind.InputAccepted or
            ShellFrameKind.OutputText or ShellFrameKind.CloseCompanion)) throw new InvalidDataException("Invalid Connector frame direction or identity.");
        bool acquired = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            linked.CancelAfter(TimeSpan.FromSeconds(5));
            await writer.WaitAsync(linked.Token).ConfigureAwait(false); acquired = true;
            await ShellWire.WriteFrameAsync(stream, header, payload, linked.Token).ConfigureAwait(false);
        }
        catch { Dispose(); throw; }
        finally { if (acquired) writer.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel(); stream.Dispose(); completion.TrySetResult();
        // Semaphore/CTS remain valid for in-flight continuations; neither owns native handles.
    }

    private static string CurrentLogonSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        GetTokenInformation(identity.AccessToken, 2, IntPtr.Zero, 0, out var length);
        if (length <= 0) throw Error();
        var groups = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetTokenInformation(identity.AccessToken, 2, groups, length, out _)) throw Error();
            int count = Marshal.ReadInt32(groups); string? logon = null;
            int offset = IntPtr.Size == 8 ? 8 : 4; int stride = IntPtr.Size == 8 ? 16 : 8;
            for (int i = 0; i < count; i++)
            {
                var entry = IntPtr.Add(groups, checked(offset + i * stride));
                uint flags = unchecked((uint)Marshal.ReadInt32(entry, IntPtr.Size));
                if ((flags & 0xc0000000) != 0xc0000000) continue;
                if (logon != null) throw new SecurityException("Ambiguous Windows logon SID.");
                logon = new SecurityIdentifier(Marshal.ReadIntPtr(entry)).Value;
            }
            return logon ?? throw new SecurityException("Windows logon SID is unavailable.");
        }
        finally { Marshal.FreeHGlobal(groups); }
    }
    private static Win32Exception Error() => new(Marshal.GetLastWin32Error());
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Size; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr value);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr information, int length, out int required);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafePipeHandle CreateNamedPipeW(string name, uint access, uint mode, uint instances, uint outSize, uint inSize, uint timeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}

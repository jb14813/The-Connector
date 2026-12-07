// TheConnectorApp/TunnelStream.cs
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TheConnectorApp;

/// <summary>
/// Resource-owning wrapper returned by ITunnelTransport.OpenForwardStreamAsync.
/// Owns the caller-facing stream, the SSH channel, the background bind task, and the
/// loopback bridge sockets. Dispose tears down everything.
/// </summary>
internal sealed class TunnelStream : IAsyncDisposable, IDisposable
{
    private readonly IAsyncDisposable[] _ownedResources;
    private int _disposed;

    public Stream Stream { get; }
    public Task Completion { get; }

    internal TunnelStream(Stream stream, Task completion, IAsyncDisposable[] ownedResources)
    {
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
        Completion = completion ?? throw new ArgumentNullException(nameof(completion));
        _ownedResources = ownedResources ?? throw new ArgumentNullException(nameof(ownedResources));
    }

    internal static TunnelStream CreateForTest(Stream stream, Task completion)
    {
        return new TunnelStream(stream, completion, Array.Empty<IAsyncDisposable>());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Stream.Close(); } catch { }
        foreach (var resource in _ownedResources)
        {
            try { await resource.DisposeAsync(); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Stream.Close(); } catch { }
        foreach (var resource in _ownedResources)
        {
            if (resource is IDisposable d)
                try { d.Dispose(); } catch { }
        }
    }
}

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FZConnector.IpcIntegrationTests;

internal sealed class FzConnectorProcessFixture : IAsyncDisposable
{
    private const int MaxFrameBytes = 64 * 1024 * 1024;
    private const uint WmClose = 0x0010;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);

    private readonly string _ownedRoot;
    private readonly NamedPipeServerStream _pipe;
    private readonly Process _process;
    private bool _disposed;

    internal int ProcessId => _process.Id;

    internal string OwnedRoot => _ownedRoot;

    internal int ExitCode => _process.ExitCode;

    private FzConnectorProcessFixture(
        string ownedRoot,
        NamedPipeServerStream pipe,
        Process process)
    {
        _ownedRoot = ownedRoot;
        _pipe = pipe;
        _process = process;
    }

    internal static async Task<FzConnectorProcessFixture> StartAsync()
    {
        string executable = RequireFileEnvironmentVariable("FZCONNECTOR_TEST_EXE");
        string dataDirectory = RequireDirectoryEnvironmentVariable("FZCONNECTOR_TEST_DATA_DIR");
        string runtimeDirectory = Environment.GetEnvironmentVariable("FZCONNECTOR_TEST_RUNTIME_DIR")
            ?? Path.GetDirectoryName(executable)
            ?? throw new InvalidOperationException("FZCONNECTOR_TEST_EXE has no parent directory.");

        if (!Directory.Exists(runtimeDirectory))
        {
            throw new DirectoryNotFoundException(
                $"FZCONNECTOR_TEST_RUNTIME_DIR does not exist: {runtimeDirectory}");
        }

        string ownedRoot = Directory.CreateTempSubdirectory("fzconnector-ipc-integration-").FullName;
        string pipeName = $"fzconnector-ipc-{Guid.NewGuid():N}";
        NamedPipeServerStream? pipe = null;
        Process? process = null;
        FzConnectorProcessFixture? fixture = null;
        Task? connection = null;
        using var connectionCts = new CancellationTokenSource(StartupTimeout);

        try
        {
            pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Message,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                1024 * 1024,
                1024 * 1024);

            connection = pipe.WaitForConnectionAsync(connectionCts.Token);

            var startInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = runtimeDirectory,
            };
            startInfo.ArgumentList.Add("--ipc-pipe");
            startInfo.ArgumentList.Add($@"\\.\pipe\{pipeName}");
            startInfo.Environment["APPDATA"] = ownedRoot;
            startInfo.Environment["LOCALAPPDATA"] = ownedRoot;
            startInfo.Environment["FZ_DATADIR"] = dataDirectory;
            startInfo.Environment["PATH"] = runtimeDirectory + Path.PathSeparator +
                (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);

            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Process.Start returned null for FZConnector.");

            await connection.WaitAsync(StartupTimeout);

            fixture = new FzConnectorProcessFixture(ownedRoot, pipe, process);
            pipe = null;
            process = null;

            using JsonDocument hello = await fixture.ReadFrameAsync(StartupTimeout);
            string? message = hello.RootElement.GetProperty("msg").GetString();
            int version = hello.RootElement.GetProperty("version").GetInt32();
            if (message != "hello" || version != 1)
            {
                throw new InvalidDataException(
                    $"Expected FZConnector hello v1, received: {hello.RootElement.GetRawText()}");
            }

            return fixture;
        }
        catch
        {
            if (fixture is not null)
            {
                await fixture.DisposeAsync();
                throw;
            }

            connectionCts.Cancel();
            pipe?.Dispose();
            if (connection is not null)
            {
                try
                {
                    await connection;
                }
                catch (Exception ex) when (
                    ex is OperationCanceledException or ObjectDisposedException or IOException)
                {
                    // Expected when setup fails before the client owns the pipe.
                }
            }

            try
            {
                if (process is not null)
                {
                    try
                    {
                        await StopProcessAsync(process);
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            finally
            {
                DeleteOwnedRoot(ownedRoot);
            }

            throw;
        }
    }

    internal async Task WriteFrameAsync<T>(T value, TimeSpan timeout)
    {
        byte[] frame = JsonSerializer.SerializeToUtf8Bytes(value);
        await WriteRawFrameAsync(frame, timeout);
    }

    internal async Task WriteRawFrameAsync(ReadOnlyMemory<byte> frame, TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        try
        {
            await _pipe.WriteAsync(frame, timeoutCts.Token);
            await _pipe.FlushAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out writing an FZConnector IPC frame.");
        }
    }

    internal async Task RequestGracefulExitAsync(TimeSpan timeout)
    {
        _process.Refresh();
        if (!_process.HasExited &&
            !TryRequestProcessClose(_process))
        {
            throw new InvalidOperationException(
                "FZConnector did not expose a main window for graceful shutdown.");
        }

        try
        {
            await _process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            string windows = DescribeOwnedWindows(_process.Id);
            throw new TimeoutException(
                $"FZConnector did not exit after its main window was closed. Windows: {windows}");
        }
    }

    private static bool TryRequestProcessClose(Process process)
    {
        process.Refresh();
        return process.CloseMainWindow() || TryPostCloseToOwnedWindow(process.Id);
    }

    private static string DescribeOwnedWindows(int processId)
    {
        var descriptions = new List<string>();
        EnumWindows((candidate, _) =>
        {
            GetWindowThreadProcessId(candidate, out uint ownerProcessId);
            if (ownerProcessId == (uint)processId)
            {
                var title = new StringBuilder(GetWindowTextLengthW(candidate) + 1);
                GetWindowTextW(candidate, title, title.Capacity);
                var className = new StringBuilder(256);
                GetClassNameW(candidate, className, className.Capacity);
                var childTexts = new List<string>();
                EnumChildWindows(candidate, (child, _) =>
                {
                    var childText = new StringBuilder(GetWindowTextLengthW(child) + 1);
                    GetWindowTextW(child, childText, childText.Capacity);
                    if (childText.Length != 0)
                    {
                        childTexts.Add(childText.ToString());
                    }
                    return true;
                }, 0);
                descriptions.Add(
                    $"0x{candidate:X} visible={IsWindowVisible(candidate)} " +
                    $"class='{className}' title='{title}' children=[{string.Join(" | ", childTexts)}]");
            }

            return true;
        }, 0);

        return descriptions.Count == 0 ? "<none>" : string.Join("; ", descriptions);
    }

    private static bool TryPostCloseToOwnedWindow(int processId)
    {
        bool posted = false;
        EnumWindows((candidate, _) =>
        {
            GetWindowThreadProcessId(candidate, out uint ownerProcessId);
            if (ownerProcessId == (uint)processId)
            {
                var className = new StringBuilder(256);
                GetClassNameW(candidate, className, className.Capacity);
                if (className.ToString() == "wxWindowNR" &&
                    GetWindowTextLengthW(candidate) > 0)
                {
                    posted = PostMessageW(candidate, WmClose, 0, 0);
                    return false;
                }
            }

            return true;
        }, 0);

        return posted;
    }

    internal async Task<JsonDocument> ReadFrameAsync(TimeSpan timeout)
    {
        using var frame = new MemoryStream();
        using var timeoutCts = new CancellationTokenSource(timeout);
        byte[] buffer = new byte[64 * 1024];

        try
        {
            do
            {
                int read = await _pipe.ReadAsync(buffer, timeoutCts.Token);
                if (read == 0)
                {
                    throw new EndOfStreamException("FZConnector closed the IPC pipe before a full frame arrived.");
                }

                if (frame.Length + read > MaxFrameBytes)
                {
                    throw new InvalidDataException($"FZConnector frame exceeded {MaxFrameBytes} bytes.");
                }

                frame.Write(buffer, 0, read);
            }
            while (!_pipe.IsMessageComplete);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out reading an FZConnector IPC frame.");
        }

        frame.Position = 0;
        return await JsonDocument.ParseAsync(frame, cancellationToken: timeoutCts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pipe.Dispose();
        try
        {
            await StopProcessAsync(_process);
        }
        finally
        {
            _process.Dispose();
            DeleteOwnedRoot(_ownedRoot);
        }
    }

    private static string RequireFileEnvironmentVariable(string name)
    {
        string value = Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"Set {name} to the exact FZConnector executable under test.");
        string fullPath = Path.GetFullPath(value);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"{name} does not exist.", fullPath);
        }

        return fullPath;
    }

    private static string RequireDirectoryEnvironmentVariable(string name)
    {
        string value = Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"Set {name} to FZConnector's data directory.");
        string fullPath = Path.GetFullPath(value);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"{name} does not exist: {fullPath}");
        }

        return fullPath;
    }

    private static async Task StopProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                TryRequestProcessClose(process);
                try
                {
                    await process.WaitForExitAsync().WaitAsync(ShutdownTimeout);
                }
                catch (TimeoutException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(ShutdownTimeout);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // The exact test-owned process exited between state checks.
        }
    }

    private static void DeleteOwnedRoot(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);
}

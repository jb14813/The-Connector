using System.Diagnostics;

var server = new ConnectorIpcServer();

// Launch FileZilla
var fzExe = @"C:\filezillabuild\compile\src\interface\.libs\filezilla.exe";
var pipePath = server.PipePath;

Log($"Pipe: {pipePath}");
Log($"Launching: {fzExe}");

var localDir = @"C:\temp";
Directory.CreateDirectory(localDir);

var psi = new ProcessStartInfo(fzExe, $"--ipc-pipe={pipePath} --connector-local={localDir}")
{
    UseShellExecute = false,
};
psi.Environment["PATH"] = @"C:\msys64\mingw64\bin;C:\filezillabuild\compile\src\engine\.libs;C:\filezillabuild\compile\src\commonui\.libs;" + Environment.GetEnvironmentVariable("PATH");
psi.Environment["FZ_DATADIR"] = @"C:\filezillabuild\src\interface";

var fzProcess = Process.Start(psi);
Log($"FileZilla PID: {fzProcess?.Id}");

server.MessageReceived += (sender, e) =>
{
    Log($"[FZ -> TC] {e.Type}: {e.RawJson}");
};

server.MessageSent += (sender, e) =>
{
    Log($"[TC -> FZ] {e}");
};

server.Disconnected += (sender, e) =>
{
    Log("FileZilla disconnected");
};

await server.StartAsync();
Log("Connected!");

// Wait for hello and send welcome
Log("Waiting for pipe communication...");

// The server automatically handles incoming messages.
// Set up handlers for each message type.
server.OnMessage("hello", async (msg, id) =>
{
    int version = msg.GetProperty("version").GetInt32();
    Log($"  Handshake: version={version}");
    await server.SendAsync(new { msg = "welcome", version = 1 });

    // Send some log messages to test the log passthrough
    await Task.Delay(100);
    await server.SendAsync(new { msg = "log", session_id = "test_session_1", level = "status", text = "The Connector is ready" });
    await server.SendAsync(new { msg = "log", session_id = "test_session_1", level = "command", text = "SSH> connecting to device..." });
    await server.SendAsync(new { msg = "log", session_id = "test_session_1", level = "reply", text = "SSH< authenticated as root" });

    // Auto-send session after handshake
    await Task.Delay(200);
    await server.SendAsync(new
    {
        msg = "open_session",
        session_id = "test_session_1",
        device_name = "TEST-DEVICE-001",
        local_dir = @"C:\temp",
        remote_dir = "/"
    });
});

server.OnMessage("session_ack", async (msg, id) =>
{
    var sid = msg.GetProperty("session_id").GetString();
    Log($"  Session acknowledged: {sid}");
    await Task.CompletedTask;
});

server.OnMessage("list", async (msg, id) =>
{
    var path = msg.GetProperty("path").GetString() ?? "/";
    var session = msg.TryGetProperty("session_id", out var s) ? s.GetString() : "";
    Log($"  List request: id={id} session={session} path={path}");

    var entries = GenerateTestListing(path);
    await server.SendAsync(new { msg = "list_result", id, success = true, path, entries });
});

// Track active transfers so we can cancel them
var activeTransfers = new System.Collections.Concurrent.ConcurrentDictionary<int, CancellationTokenSource>();

server.OnMessage("cancel", async (msg, id) =>
{
    Log($"  Cancel: id={id}");
    if (activeTransfers.TryRemove(id, out var cts))
    {
        cts.Cancel();
    }
    await Task.CompletedTask;
});

server.OnMessage("queue_pause", async (msg, id) =>
{
    Log("  Queue paused (nothing to do in test server)");
    await Task.CompletedTask;
});

server.OnMessage("queue_resume", async (msg, id) =>
{
    Log("  Queue resumed");
    await Task.CompletedTask;
});

server.OnMessage("download", async (msg, id) =>
{
    var remotePath = msg.GetProperty("remote_path").GetString() ?? "";
    var localPath = msg.TryGetProperty("local_path", out var lp) ? lp.GetString() : "";
    Log($"  Download: id={id} remote={remotePath} local={localPath}");

    var cts = new CancellationTokenSource();
    activeTransfers[id] = cts;
    var ct = cts.Token;

    try
    {
        // Check if the local file already exists — ask FileZilla what to do
        if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
        {
            var fi = new FileInfo(localPath);
            Log($"  Local file exists ({fi.Length} bytes), asking user...");

            var fileExistsMsg = new
            {
                msg = "file_exists",
                id,
                session_id = "test_session_1",
                download = true,
                local_path = localPath,
                local_size = fi.Length,
                local_time = fi.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                remote_name = Path.GetFileName(remotePath),
                remote_size = 5_000_000L,
                remote_time = "2026-04-11T14:30:00Z",
                can_resume = true
            };

            var replyReceived = new TaskCompletionSource<string>();
            server.OnMessage("file_exists_reply", async (replyMsg, replyId) =>
            {
                if (replyId == id)
                {
                    var action = replyMsg.TryGetProperty("action", out var a) ? a.GetString() : "skip";
                    replyReceived.TrySetResult(action ?? "skip");
                }
                await Task.CompletedTask;
            });

            await server.SendAsync(fileExistsMsg);
            var userAction = await replyReceived.Task.WaitAsync(ct);
            Log($"  User chose: {userAction}");

            if (userAction == "skip")
            {
                await server.SendAsync(new { msg = "transfer_done", id, success = true });
                Log($"  Download skipped: id={id}");
                return;
            }
        }

        // Simulate transfer with progress
        long total = 5_000_000;
        for (int i = 1; i <= 10; i++)
        {
            await Task.Delay(300, ct);
            long bytes = total * i / 10;
            await server.SendAsync(new { msg = "transfer_progress", id, bytes, total });
            Log($"  Progress: {bytes}/{total} ({i * 10}%)");
        }
        await server.SendAsync(new { msg = "transfer_done", id, success = true });
        Log($"  Download complete: id={id}");
    }
    catch (OperationCanceledException)
    {
        await server.SendAsync(new { msg = "transfer_done", id, success = false, error = "Cancelled by user" });
        Log($"  Download cancelled: id={id}");
    }
    finally
    {
        activeTransfers.TryRemove(id, out _);
        cts.Dispose();
    }
});

server.OnMessage("upload", async (msg, id) =>
{
    var localPath = msg.TryGetProperty("local_path", out var lp) ? lp.GetString() : "";
    var remotePath = msg.GetProperty("remote_path").GetString() ?? "";
    Log($"  Upload: id={id} local={localPath} remote={remotePath}");

    long total = 3_000_000;
    for (int i = 1; i <= 10; i++)
    {
        await Task.Delay(200);
        long bytes = total * i / 10;
        await server.SendAsync(new { msg = "transfer_progress", id, bytes, total });
    }
    await server.SendAsync(new { msg = "transfer_done", id, success = true });
    Log($"  Upload complete: id={id}");
});

server.OnMessage("delete", async (msg, id) =>
{
    var path = msg.GetProperty("path").GetString() ?? "";
    var files = msg.GetProperty("files");
    Log($"  Delete: id={id} path={path} files={files}");
    await server.SendAsync(new { msg = "result", id, success = true });
});

server.OnMessage("rmdir", async (msg, id) =>
{
    var path = msg.GetProperty("path").GetString() ?? "";
    var dir = msg.GetProperty("dir").GetString() ?? "";
    Log($"  Rmdir: id={id} path={path} dir={dir}");
    await server.SendAsync(new { msg = "result", id, success = true });
});

server.OnMessage("mkdir", async (msg, id) =>
{
    var path = msg.GetProperty("path").GetString() ?? "";
    Log($"  Mkdir: id={id} path={path}");
    await server.SendAsync(new { msg = "result", id, success = true });
});

server.OnMessage("rename", async (msg, id) =>
{
    var fromPath = msg.GetProperty("from_path").GetString() ?? "";
    var fromName = msg.GetProperty("from_name").GetString() ?? "";
    var toPath = msg.GetProperty("to_path").GetString() ?? "";
    var toName = msg.GetProperty("to_name").GetString() ?? "";
    Log($"  Rename: id={id} {fromPath}/{fromName} -> {toPath}/{toName}");
    await server.SendAsync(new { msg = "result", id, success = true });
});

server.OnMessage("chmod", async (msg, id) =>
{
    var path = msg.GetProperty("path").GetString() ?? "";
    var file = msg.GetProperty("file").GetString() ?? "";
    var perms = msg.GetProperty("perms").GetString() ?? "";
    Log($"  Chmod: id={id} {path}/{file} perms={perms}");
    await server.SendAsync(new { msg = "result", id, success = true });
});

// Keep running until pipe disconnects or stdin closes
Log("Server running. Press Enter or close FileZilla to stop.");

try
{
    if (Console.IsInputRedirected)
    {
        // Non-interactive: wait for disconnect
        await server.WaitForDisconnectAsync();
    }
    else
    {
        // Interactive: wait for Enter
        await Task.Run(() => Console.ReadLine());
    }
}
catch { }

server.Dispose();
Log("Shut down.");

// === Helpers ===

object[] GenerateTestListing(string path)
{
    // Normalize path for matching
    var p = path.TrimEnd('/');
    if (string.IsNullOrEmpty(p)) p = "/";

    return p switch
    {
        "/" =>
        [
            new { name = "documents", size = 0L, dir = true, modified = "2026-04-10T12:00:00Z", perms = "drwxr-xr-x", owner = "root root" },
            new { name = "backups", size = 0L, dir = true, modified = "2026-04-09T08:00:00Z", perms = "drwxr-x---", owner = "root root" },
            new { name = "logs", size = 0L, dir = true, modified = "2026-04-11T06:30:00Z", perms = "drwxr-xr-x", owner = "root root" },
            new { name = "readme.txt", size = 1234L, dir = false, modified = "2026-04-10T15:30:00Z", perms = "-rw-r--r--", owner = "user staff" },
            new { name = "config.json", size = 4567L, dir = false, modified = "2026-04-08T09:15:00Z", perms = "-rw-r-----", owner = "root root" },
            new { name = "backup.tar.gz", size = 104857600L, dir = false, modified = "2026-04-09T03:00:00Z", perms = "-rw-r--r--", owner = "root root" },
            new { name = "deploy.sh", size = 2048L, dir = false, modified = "2026-04-07T14:22:00Z", perms = "-rwxr-xr-x", owner = "user staff" },
        ],
        "/documents" =>
        [
            new { name = "reports", size = 0L, dir = true, modified = "2026-04-10T08:00:00Z", perms = "drwxr-xr-x", owner = "user staff" },
            new { name = "notes.txt", size = 512L, dir = false, modified = "2026-04-10T16:45:00Z", perms = "-rw-rw-r--", owner = "user staff" },
            new { name = "draft.md", size = 1024L, dir = false, modified = "2026-04-09T10:00:00Z", perms = "-rw-r--r--", owner = "user staff" },
        ],
        "/documents/reports" =>
        [
            new { name = "q1.pdf", size = 2500000L, dir = false, modified = "2026-03-31T10:00:00Z", perms = "-rw-r--r--", owner = "user staff" },
            new { name = "q2.pdf", size = 3100000L, dir = false, modified = "2026-04-01T11:30:00Z", perms = "-rw-r--r--", owner = "user staff" },
        ],
        "/backups" =>
        [
            new { name = "backup_2026_04_09.tar.gz", size = 50000000L, dir = false, modified = "2026-04-09T03:00:00Z", perms = "-rw-r--r--", owner = "root root" },
            new { name = "backup_2026_04_10.tar.gz", size = 52000000L, dir = false, modified = "2026-04-10T03:00:00Z", perms = "-rw-r--r--", owner = "root root" },
        ],
        "/logs" =>
        [
            new { name = "app.log", size = 50000L, dir = false, modified = "2026-04-11T01:00:00Z", perms = "-rw-r--r--", owner = "root root" },
            new { name = "error.log", size = 75000L, dir = false, modified = "2026-04-11T02:00:00Z", perms = "-rw-r--r--", owner = "root root" },
        ],
        _ => Array.Empty<object>()  // unknown path → empty listing
    };
}

void Log(string message)
{
    Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
}

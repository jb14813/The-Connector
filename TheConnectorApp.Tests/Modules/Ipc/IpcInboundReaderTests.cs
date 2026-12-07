using System.Text.Json;
using TheConnectorApp.Modules.Ipc;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Ipc;

public sealed class IpcInboundReaderTests
{
    [Fact]
    public void Dispatch_Hello_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Hello,
        """{"msg":"hello","version":1}""",
        new HelloFrame(IpcMsg.Hello, 1));

    [Fact]
    public void Dispatch_SessionAck_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.SessionAck,
        """{"msg":"session_ack","session_id":"session-1"}""",
        new SessionAckFrame(IpcMsg.SessionAck, "session-1"));

    [Fact]
    public void Dispatch_List_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.List,
        """{"msg":"list","id":1,"session_id":"session-1","path":"/logs"}""",
        new ListFrame(IpcMsg.List, 1, "session-1", "/logs"));

    [Fact]
    public void Dispatch_Download_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Download,
        """{"msg":"download","id":2,"session_id":"session-1","remote_path":"/remote/a.txt","local_path":"C:\\local\\a.txt"}""",
        new DownloadFrame(IpcMsg.Download, 2, "session-1", "/remote/a.txt", "C:\\local\\a.txt"));

    [Fact]
    public void Dispatch_Upload_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Upload,
        """{"msg":"upload","id":3,"session_id":"session-1","remote_path":"/remote/b.txt","local_path":"C:\\local\\b.txt"}""",
        new UploadFrame(IpcMsg.Upload, 3, "session-1", "/remote/b.txt", "C:\\local\\b.txt"));

    [Fact]
    public void Dispatch_Delete_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Delete,
        """{"msg":"delete","id":4,"session_id":"session-1","path":"/remote","files":["a.txt","b.txt"]}""",
        new DeleteFrame(IpcMsg.Delete, 4, "session-1", "/remote", ["a.txt", "b.txt"]));

    [Fact]
    public void Dispatch_Rmdir_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Rmdir,
        """{"msg":"rmdir","id":5,"session_id":"session-1","path":"/remote","dir":"old"}""",
        new RmdirFrame(IpcMsg.Rmdir, 5, "session-1", "/remote", "old"));

    [Fact]
    public void Dispatch_Mkdir_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Mkdir,
        """{"msg":"mkdir","id":6,"session_id":"session-1","path":"/remote/new"}""",
        new MkdirFrame(IpcMsg.Mkdir, 6, "session-1", "/remote/new"));

    [Fact]
    public void Dispatch_Rename_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Rename,
        """{"msg":"rename","id":7,"session_id":"session-1","from_path":"/remote","from_name":"old.txt","to_path":"/archive","to_name":"new.txt"}""",
        new RenameFrame(IpcMsg.Rename, 7, "session-1", "/remote", "old.txt", "/archive", "new.txt"));

    [Fact]
    public void Dispatch_Chmod_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Chmod,
        """{"msg":"chmod","id":8,"session_id":"session-1","path":"/remote","file":"run.sh","perms":"0755"}""",
        new ChmodFrame(IpcMsg.Chmod, 8, "session-1", "/remote", "run.sh", "0755"));

    [Fact]
    public void Dispatch_FileExistsReply_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.FileExistsReply,
        """{"msg":"file_exists_reply","id":9,"action":"rename","new_name":"copy.txt"}""",
        new FileExistsReplyFrame(IpcMsg.FileExistsReply, 9, "rename", "copy.txt"));

    [Fact]
    public void Dispatch_Cancel_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.Cancel,
        """{"msg":"cancel","id":10,"session_id":"session-1"}""",
        new CancelFrame(IpcMsg.Cancel, 10, "session-1"));

    [Fact]
    public void Dispatch_QueuePause_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.QueuePause,
        """{"msg":"queue_pause","session_id":"session-1"}""",
        new QueuePauseFrame(IpcMsg.QueuePause, "session-1"));

    [Fact]
    public void Dispatch_QueueResume_RoutesSemanticPayload() => AssertDispatch(
        IpcMsg.QueueResume,
        """{"msg":"queue_resume","session_id":"session-1"}""",
        new QueueResumeFrame(IpcMsg.QueueResume, "session-1"));

    [Fact]
    public void Dispatch_UnknownMessage_RoutesOriginalDocumentToUnknown()
    {
        using var document = JsonDocument.Parse("""{"msg":"future_message","value":42}""");
        var visitor = new RecordingVisitor();

        IpcInboundReader.Dispatch(document, visitor);

        Assert.Equal("future_message", visitor.UnknownMessage);
        Assert.Same(document, visitor.UnknownDocument);
        Assert.Null(visitor.Frame);
    }

    [Theory]
    [InlineData("""{"value":42}""")]
    [InlineData("""{"msg":42,"value":"wrong discriminator type"}""")]
    public void Dispatch_MissingOrNonStringMessage_ReportsBoundedRawFrame(string json)
    {
        using var document = JsonDocument.Parse(json);
        var visitor = new RecordingVisitor();

        IpcInboundReader.Dispatch(document, visitor);

        Assert.StartsWith("(missing msg field) raw=", visitor.UnknownMessage);
        Assert.Contains(document.RootElement.GetRawText(), visitor.UnknownMessage);
        Assert.Same(document, visitor.UnknownDocument);
        Assert.Null(visitor.Frame);
    }

    [Fact]
    public void Dispatch_MissingMessageWithLongPayload_TruncatesRawDiagnostic()
    {
        var json = JsonSerializer.Serialize(new { value = new string('x', 600) });
        using var document = JsonDocument.Parse(json);
        var visitor = new RecordingVisitor();

        IpcInboundReader.Dispatch(document, visitor);

        var raw = document.RootElement.GetRawText();
        var expected = $"(missing msg field) raw={raw[..500]}...";
        Assert.Equal(expected, visitor.UnknownMessage);
        Assert.Same(document, visitor.UnknownDocument);
        Assert.Null(visitor.Frame);
    }

    private static void AssertDispatch<T>(string messageType, string json, T expectedFrame)
        where T : class
    {
        using var document = JsonDocument.Parse(json);
        var visitor = new RecordingVisitor();

        IpcInboundReader.Dispatch(document, visitor);

        Assert.Equal(messageType, visitor.Route);
        var actualFrame = Assert.IsType<T>(visitor.Frame);
        Assert.Equivalent(expectedFrame, actualFrame, strict: true);
    }

    private sealed class RecordingVisitor : IpcInboundVisitor
    {
        public string? Route { get; private set; }
        public object? Frame { get; private set; }
        public string? UnknownMessage { get; private set; }
        public JsonDocument? UnknownDocument { get; private set; }

        private void Capture(string route, object frame)
        {
            Route = route;
            Frame = frame;
        }

        public override void OnHello(HelloFrame frame) => Capture(IpcMsg.Hello, frame);
        public override void OnSessionAck(SessionAckFrame frame) => Capture(IpcMsg.SessionAck, frame);
        public override void OnList(ListFrame frame) => Capture(IpcMsg.List, frame);
        public override void OnDownload(DownloadFrame frame) => Capture(IpcMsg.Download, frame);
        public override void OnUpload(UploadFrame frame) => Capture(IpcMsg.Upload, frame);
        public override void OnDelete(DeleteFrame frame) => Capture(IpcMsg.Delete, frame);
        public override void OnRmdir(RmdirFrame frame) => Capture(IpcMsg.Rmdir, frame);
        public override void OnMkdir(MkdirFrame frame) => Capture(IpcMsg.Mkdir, frame);
        public override void OnRename(RenameFrame frame) => Capture(IpcMsg.Rename, frame);
        public override void OnChmod(ChmodFrame frame) => Capture(IpcMsg.Chmod, frame);
        public override void OnFileExistsReply(FileExistsReplyFrame frame) => Capture(IpcMsg.FileExistsReply, frame);
        public override void OnCancel(CancelFrame frame) => Capture(IpcMsg.Cancel, frame);
        public override void OnQueuePause(QueuePauseFrame frame) => Capture(IpcMsg.QueuePause, frame);
        public override void OnQueueResume(QueueResumeFrame frame) => Capture(IpcMsg.QueueResume, frame);

        public override void OnUnknown(string msgType, JsonDocument document)
        {
            UnknownMessage = msgType;
            UnknownDocument = document;
        }
    }
}

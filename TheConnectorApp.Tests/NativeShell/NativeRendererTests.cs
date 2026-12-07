using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using Microsoft.Terminal.Wpf;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[CollectionDefinition("Native renderer desktop", DisableParallelization = true)]
public sealed class NativeRendererCollection { }

[Collection("Native renderer desktop")]
public sealed class NativeRendererTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [StaFact]
    public void DotNet9HostUsesOnlyAuditedRendererDllsWithoutXamlFramework()
    {
        using var host = new RendererHost();
        host.Connection.Output("native renderer closure\x1b[6n");
        Application.DoEvents();
        Assert.Equal(9, Environment.Version.Major);
        Assert.True(IsWindowVisible(host.Container.Handle));
        var modules = System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>().ToArray();
        var terminalModules = modules.Where(m => m.ModuleName.StartsWith("Microsoft.Terminal.", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Contains(terminalModules, m => m.ModuleName == "Microsoft.Terminal.Control.dll");
        Assert.Contains(terminalModules, m => m.ModuleName == "Microsoft.Terminal.Wpf.dll");
        Assert.Equal(2, terminalModules.Length);
        Assert.DoesNotContain(modules, m => m.ModuleName.StartsWith("Microsoft.UI.Xaml", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(modules, m => m.ModuleName == "Microsoft.Web.WebView2.Wpf.dll");
        foreach (var module in modules.OrderBy(m => m.ModuleName)) output.WriteLine($"{module.ModuleName}: {module.FileName}");
    }
    // Removing the remote clipboard no-op lets OSC52 overwrite this sentinel.
    [StaFact]
    public void RemoteOsc52CannotOverwriteClipboard()
    {
        WithClipboard(() =>
        {
            using var host = new RendererHost();
            Clipboard.SetText("connector-clipboard-sentinel");
            host.Connection.Output("\x1b]52;c;cmVtb3Rl");
            host.Connection.Output("\a");
            Assert.Equal("connector-clipboard-sentinel", Clipboard.GetText());
            host.Connection.Output("\x1b]52;c;cmVtb3Rl\x1b\\");
            Assert.Equal("connector-clipboard-sentinel", Clipboard.GetText());
            host.Connection.Output("\x1b]52;c;?\a");
            Assert.Empty(host.Connection.Input);
        });
    }

    // A NUL-terminated output ABI discards BC, observable via cursor position.
    [StaFact]
    public void EmbeddedNulDoesNotTruncateFollowingOutput()
    {
        using var host = new RendererHost();
        host.Connection.Output("A\0BC");
        host.Connection.Output("\x1b[6n");
        Assert.Equal("\x1b[1;4R", string.Concat(host.Connection.Input));
    }

    // Without explicit WPF disposal the HWND and output subscription stay alive.
    [StaFact]
    public void ExplicitDisposalDestroysNativeHostAndDetachesCallbacks()
    {
        using var host = new RendererHost();
        var hwnd = host.Container.Handle;
        Assert.True(IsWindow(hwnd));
        Assert.IsAssignableFrom<IDisposable>(host.Terminal).Dispose();
        Assert.False(IsWindow(hwnd));
        Assert.Equal(0, host.Connection.SubscriberCount);
        host.Connection.Output("late\x1b[6n");
        Application.DoEvents();
        Assert.Empty(host.Connection.Input);
    }

    [StaFact]
    public void CharacterInputPreservesNulAndCtrlC()
    {
        using var host = new RendererHost();
        var keyboard = new byte[256];
        Assert.True(GetKeyboardState(keyboard));
        var control = (byte[])keyboard.Clone();
        control[0x11] = control[0xA2] = 0x80;
        try
        {
            Assert.True(SetKeyboardState(control));
            SendMessage(host.Container.Handle, 0x0100, new IntPtr(0x20), new IntPtr(0x39 << 16));
            SendMessage(host.Container.Handle, 0x0102, new IntPtr(0x20), new IntPtr(0x39 << 16));
        }
        finally { Assert.True(SetKeyboardState(keyboard)); }
        SendMessage(host.Container.Handle, 0x0102, new IntPtr(3), IntPtr.Zero);
        Assert.Equal("\0\u0003", string.Concat(host.Connection.Input));
    }

    [StaFact]
    public void ExplicitSelectionCopyRemainsAvailableAfterMoreOutput()
    {
        WithClipboard(() =>
        {
            using var host = new RendererHost();
            host.Connection.Output("SELECTME\r\n");
            Application.DoEvents();
            SelectFirstWord(host);
            Assert.True(TerminalIsSelectionActive(GetWindowLongPtr(host.Container.Handle, -21)), "Selection must be established before testing persistence.");
            host.Connection.Output("more output");
            Assert.True(TerminalIsSelectionActive(GetWindowLongPtr(host.Container.Handle, -21)), "Incoming output cleared selection.");
            Assert.Equal("SELECTME", host.Terminal.GetSelectedText().TrimEnd());
            SelectFirstWord(host);
            WaitForClipboardAvailable();
            SendMessage(host.Container.Handle, 0x0204, IntPtr.Zero, new IntPtr(2 | (2 << 16)));
            Assert.Equal("SELECTME", ReadNativeClipboard().TrimEnd());
            Assert.Empty(host.Connection.Input);
        });
    }

    [StaFact]
    public void ManualScrollbackDoesNotFollowIncomingOutput()
    {
        using var host = new RendererHost();
        for (var i = 0; i < 100; i++) host.Connection.Output($"line {i}\r\n");
        Application.DoEvents();
        var scrollbar = FindVisual<System.Windows.Controls.Primitives.ScrollBar>(host.Terminal)!;
        Assert.True(scrollbar.Value > 0);
        SendMessage(host.Container.Handle, 0x020A, new IntPtr(120 << 16), IntPtr.Zero);
        Application.DoEvents();
        var scrolled = scrollbar.Value;
        Assert.True(scrolled < scrollbar.Maximum);
        host.Connection.Output("incoming\r\n");
        Application.DoEvents();
        Assert.Equal(scrolled, scrollbar.Value);
    }

    private static void SelectFirstWord(RendererHost host)
    {
        // Native drag selection without global pointer input.
        var point = new IntPtr(2 | (2 << 16));
        SendMessage(host.Container.Handle, 0x0201, new IntPtr(1), point);
        SendMessage(host.Container.Handle, 0x0200, new IntPtr(1), new IntPtr(100 | (2 << 16)));
        SendMessage(host.Container.Handle, 0x0202, IntPtr.Zero, point);
    }

    private static T? FindVisual<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var found = FindVisual<T>(VisualTreeHelper.GetChild(parent, i));
            if (found != null) return found;
        }
        return null;
    }

    [StaTheory]
    [InlineData(false, "one\rtwo\rthree\rfour[201~")]
    [InlineData(true, "\x1b[200~one\rtwo\rthree\rfour[201~\x1b[201~")]
    public void DeliberatePasteNormalizesLinesStripsEscapeAndHonorsBracketedMode(bool bracketed, string expected)
    {
        WithClipboard(() =>
        {
            using var host = new RendererHost();
            if (bracketed) host.Connection.Output("\x1b[?2004h");
            Clipboard.SetText("one\r\ntwo\nthree\rfour\x1b[201~");
            Assert.Empty(host.Connection.Input);
            WaitForClipboardAvailable();
            SendMessage(host.Container.Handle, 0x0204, IntPtr.Zero, new IntPtr(10 | (10 << 16)));
            Assert.Equal(expected, string.Concat(host.Connection.Input));
        });
    }

    internal static void WithClipboard(Action action)
    {
        var original = Clipboard.GetDataObject();
        var saved = new DataObject();
        if (original != null)
            foreach (var format in original.GetFormats(false))
                saved.SetData(format, false, original.GetData(format, false));
        try { action(); }
        finally
        {
            if (saved.GetFormats(false).Length == 0) Clipboard.Clear();
            else Clipboard.SetDataObject(saved, true);
        }
    }

    private static void WaitForClipboardAvailable()
    {
        // Clipboard managers may briefly inspect newly assigned clipboard data.
        // Gate on actual ownership, not a fixed delay or a retry of the behavior.
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!OpenClipboard(IntPtr.Zero))
        {
            Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(3), "System clipboard is held by another process.");
            System.Threading.Thread.Sleep(10);
        }
        Assert.True(CloseClipboard());
    }

    private static string ReadNativeClipboard()
    {
        Assert.True(OpenClipboard(IntPtr.Zero));
        try
        {
            var data = GetClipboardData(13);
            Assert.NotEqual(IntPtr.Zero, data);
            var pointer = GlobalLock(data);
            Assert.NotEqual(IntPtr.Zero, pointer);
            try { return Marshal.PtrToStringUni(pointer)!; }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    internal sealed class RendererHost : IDisposable
    {
        private readonly Form form = new() { Width = 800, Height = 500, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Left = -10000, Top = -10000 };
        internal TerminalControl Terminal { get; } = new();
        internal RecordingConnection Connection { get; } = new();
        internal TerminalContainer Container => FindContainer(Terminal)!;
        internal RendererHost()
        {
            var element = new ElementHost { Dock = DockStyle.Fill, Child = Terminal };
            form.Controls.Add(element);
            form.Show();
            Application.DoEvents();
            Assert.NotEqual(IntPtr.Zero, Container.Handle);
            Terminal.Connection = Connection;
        }
        public void Dispose()
        {
            (Terminal as object as IDisposable)?.Dispose();
            form.Dispose();
            Application.DoEvents();
        }
        private static TerminalContainer? FindContainer(System.Windows.DependencyObject parent)
        {
            if (parent is TerminalContainer container) return container;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var found = FindContainer(VisualTreeHelper.GetChild(parent, i));
                if (found != null) return found;
            }
            return null;
        }
    }

    internal sealed class RecordingConnection : ITerminalConnection
    {
        public event EventHandler<TerminalOutputEventArgs>? TerminalOutput;
        internal List<string> Input { get; } = new();
        internal int SubscriberCount => TerminalOutput?.GetInvocationList().Length ?? 0;
        internal void Output(string value) => TerminalOutput?.Invoke(this, new TerminalOutputEventArgs(value));
        public void Start() { }
        public void WriteInput(string data) => Input.Add(data);
        public void Resize(uint rows, uint columns) { }
        public void Close() { }
    }

    [DllImport("user32.dll")]
    internal static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    internal static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] keys);
    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] keys);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("Microsoft.Terminal.Control.dll", CallingConvention = CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool TerminalIsSelectionActive(IntPtr terminal);
    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);
}

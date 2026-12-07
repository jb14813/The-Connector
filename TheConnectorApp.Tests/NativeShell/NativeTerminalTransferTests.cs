using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DependencyObject = System.Windows.DependencyObject;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using Microsoft.Terminal.Wpf;
using TheConnectorApp.NativeShell;
using Xunit;
using Xunit.Abstractions;

namespace TheConnectorApp.Tests.NativeShell;

[Collection("Native renderer desktop")]
public sealed class NativeTerminalTransferTests(ITestOutputHelper output)
{
    // Control case for the gate's teardown observation. Form.Close destroys
    // children before managed disposal; a nonzero private pointer is not a live HWND.
    [StaFact]
    public void UnmovedFormCloseDestroysNativeWindowAndInvalidatesOutput()
    {
        using var form = CreateForm();
        var view = new NativeTerminalView { Dock = DockStyle.Fill };
        form.Controls.Add(view);
        form.Show();
        Application.DoEvents();
        Assert.True(view.IsReady);
        var container = FindVisual<TerminalContainer>(GetTerminal(view))!;
        var hwnd = container.Handle;
        var pointer = NativePointer(container);
        var input = new List<string>();
        view.InputReceived += input.Add;
        form.Close();
        view.AppendOutput("late\x1b[6n");
        Application.DoEvents();
        Assert.True(view.IsDisposed);
        Assert.False(view.IsReady);
        Assert.False(IsWindow(hwnd));
        Assert.Empty(input);
        output.WriteLine($"Unmoved Form.Close: HWND={hwnd}; native pointer before/after={pointer}/{NativePointer(container)}; IsWindow={IsWindow(hwnd)}; IsDisposed={view.IsDisposed}; IsReady={view.IsReady}.");
    }

    // Characterizes the prerequisite for pop-out: an intact page move must not
    // recreate the native terminal, silently lose its buffer, or kill its channel.
    // IsReady alone cannot catch this: it stays true across native destruction.
    [StaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void IntactPageMovePreservesInitializedNativeTreeAndSession(bool hidden)
    {
        var source = new ControlledShellSource();
        var owner = new ShellSessionOwner(source);
        using var sourceForm = CreateForm();
        using var destinationForm = CreateForm();
        using var returnForm = CreateForm();
        var sourceTabs = AddTabs(sourceForm);
        var destinationTabs = AddTabs(destinationForm);
        var returnTabs = AddTabs(returnForm);
        var page = new TabPage("Moving shell");
        var view = new NativeTerminalView { Dock = DockStyle.Fill };
        page.Controls.Add(view);
        sourceTabs.TabPages.Add(page);
        var readyCount = 0;
        var viewDisposals = 0;
        var pageDisposals = 0;
        var input = new List<string>();
        var sizes = new List<(int Columns, int Rows)>();
        ShellSession? session = null;
        view.Ready += (_, _) =>
        {
            readyCount++;
            var terminal = GetTerminal(view);
            Assert.True(owner.TryOpen(terminal.Columns, terminal.Rows, out session));
        };
        view.InputReceived += text =>
        {
            input.Add(text);
            Assert.True(session!.TryQueueInput(text));
        };
        view.TerminalResized += (columns, rows) =>
        {
            sizes.Add((columns, rows));
            session?.Resize(columns, rows);
        };
        view.Disposed += (_, _) => { viewDisposals++; session?.Close(); };
        page.Disposed += (_, _) => pageDisposals++;

        try
        {
            sourceForm.Show();
            destinationForm.Show();
            returnForm.Show();
            PumpUntil(() => readyCount == 1 && session?.State == ShellSessionState.Open);
            Assert.True(view.IsReady);
            var channel = Assert.Single(source.Channels);
            var sessionId = session!.Id;
            var terminal = GetTerminal(view);
            var container = FindVisual<TerminalContainer>(terminal)!;
            var element = Assert.Single(view.Controls.OfType<ElementHost>());
            var nativeDestroyMessages = 0;
            var nativeMessages = new List<int>();
            var viewDestroyed = 0;
            var elementDestroyed = 0;
            var pageDestroyed = 0;
            var stage = "initialized";
            view.HandleDestroyed += (_, _) => { viewDestroyed++; output.WriteLine($"{stage}: view HandleDestroyed"); };
            element.HandleDestroyed += (_, _) => { elementDestroyed++; output.WriteLine($"{stage}: ElementHost HandleDestroyed"); };
            page.HandleDestroyed += (_, _) => { pageDestroyed++; output.WriteLine($"{stage}: page HandleDestroyed"); };
            container.MessageHook += (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == 0x0002 || message == 0x0082)
                {
                    nativeDestroyMessages++;
                    nativeMessages.Add(message);
                    output.WriteLine($"{stage}: native HWND 0x{hwnd:X} message 0x{message:X}");
                }
                return IntPtr.Zero;
            };
            var original = Capture();
            Log(original);
            Assert.NotEqual(IntPtr.Zero, original.NativeTerminal);
            Assert.Equal(original.NativeTerminal, GetWindowLongPtr(original.NativeHwnd, -21));

            // Real channel -> session -> view output, including content beyond
            // the viewport. ED2 erases only the display, not the saved history.
            Feed("HISTORY\r\n" + string.Concat(Enumerable.Repeat("middle\r\n", 98)) + "TAIL\r\n\x1b[2J\x1b[HAB");
            AssertHistoryAndDisplay("AB");
            if (hidden)
            {
                sourceTabs.TabPages.Add(new TabPage("Selected peer"));
                sourceTabs.SelectedIndex = 1;
                Application.DoEvents();
                Assert.False(view.Visible);
                Assert.True(view.IsReady);
                AssertIntact("initialized hidden source");
            }
            else Assert.Same(page, sourceTabs.SelectedTab);

            stage = "destination.TabPages.Add(page)";
            destinationTabs.TabPages.Add(page);
            AssertIntact(stage);
            stage = "destination.SelectedTab = page";
            destinationTabs.SelectedTab = page;
            AssertIntact(stage);
            Application.DoEvents();
            AssertIntact("destination message pump");
            Assert.DoesNotContain(page, sourceTabs.TabPages.Cast<TabPage>());
            Assert.Same(page, destinationTabs.SelectedTab);

            stage = "sourceForm.Close()";
            sourceForm.Close();
            Application.DoEvents();
            AssertIntact(stage);
            view.AppendOutput("CD\x1b[6n");
            PumpUntil(() => input.Count > 0);
            Assert.Equal("\x1b[1;5R", string.Concat(input));
            PumpUntil(() => channel.WrittenText == "\x1b[1;5R");
            AssertHistoryAndDisplay("ABCD");

            stage = "resize destination";
            var oldSize = (terminal.Columns, terminal.Rows);
            destinationForm.ClientSize = new Size(980, 640);
            Application.DoEvents();
            AssertIntact(stage);
            Assert.NotEqual(oldSize, (terminal.Columns, terminal.Rows));
            PumpUntil(() => channel.Resizes.Contains((terminal.Columns, terminal.Rows)));
            Assert.All(sizes, size => Assert.True(size.Columns > 0 && size.Rows > 0));
            Assert.All(channel.Resizes, size => Assert.True(size.Item1 > 0 && size.Item2 > 0));
            Assert.True(channel.InitialSize.Item1 > 0 && channel.InitialSize.Item2 > 0);
            var dpi = VisualTreeHelper.GetDpi(container);
            output.WriteLine($"PTY resize: initial={channel.InitialSize}; before resize={oldSize}; after resize={(terminal.Columns, terminal.Rows)}; session={sessionId}; channel managed identity={RuntimeHelpers.GetHashCode(channel)}; native DPI={dpi.PixelsPerInchX}/{dpi.PixelsPerInchY}.");
            AssertHistoryAndDisplay("ABCD");

            stage = "return.TabPages.Add(page) after original closed";
            returnTabs.TabPages.Add(page);
            AssertIntact(stage);
            returnTabs.SelectedTab = page;
            Application.DoEvents();
            destinationForm.Close();
            Application.DoEvents();
            AssertIntact("return selected and intermediate host closed");
            AssertHistoryAndDisplay("ABCD");
            input.Clear();
            Feed("\x1b[HEF\x1b[6n");
            PumpUntil(() => input.Count > 0);
            Assert.Equal("\x1b[1;3R", string.Concat(input));
            PumpUntil(() => channel.WrittenText == "\x1b[1;5R\x1b[1;3R");
            AssertHistoryAndDisplay("EFCD");
            Assert.Equal(sessionId, session.Id);

            stage = "final host close";
            returnForm.Close();
            Application.DoEvents();
            session.Completion.WaitAsync(ShellSessionTests.Deadline).GetAwaiter().GetResult();
            Assert.True(view.IsDisposed);
            Assert.False(view.IsReady);
            Assert.False(IsWindow(original.NativeHwnd));
            // Normal Form-owned destruction may leave this private field nonzero
            // after WM_DESTROY tears down the native renderer. Never dereference
            // it now or mistake its value for a surviving HWND (see control case).
            Assert.Equal(2, nativeDestroyMessages); // WM_DESTROY and WM_NCDESTROY, once each.
            Assert.Equal(new[] { 0x0002, 0x0082 }, nativeMessages);
            Assert.Equal(1, viewDestroyed);
            Assert.Equal(1, elementDestroyed);
            Assert.Equal(1, pageDestroyed);
            Assert.Equal(1, viewDisposals);
            Assert.Equal(1, pageDisposals);
            Assert.Equal(1, channel.DisposeCount);
            Assert.Equal(1, readyCount);
            Assert.Equal(1, source.OpenCalls);
            Assert.Equal(0, owner.ReservedCount);
            input.Clear();
            view.AppendOutput("late\x1b[6n");
            Application.DoEvents();
            Assert.Empty(input);
            output.WriteLine($"Final cleanup: native destroy messages={nativeDestroyMessages}, view/page disposals={viewDisposals}/{pageDisposals}, channel disposals={channel.DisposeCount}; private pointer={NativePointer(container)}; IsWindow={IsWindow(original.NativeHwnd)}");

            void Feed(string text)
            {
                channel.Feed(Encoding.UTF8.GetBytes(text));
                PumpUntil(() => session.PendingOutputCharacters == text.Length);
                view.AppendOutput(session.DrainOutput());
                Application.DoEvents();
            }

            NativeIdentity Capture() => new(page.Handle, view.Handle, element.Handle, container.Handle, NativePointer(container));
            void Log(NativeIdentity identity) => output.WriteLine($"{stage}; hidden={hidden}; managed page/view/element/terminal/container={RuntimeHelpers.GetHashCode(page)}/{RuntimeHelpers.GetHashCode(view)}/{RuntimeHelpers.GetHashCode(element)}/{RuntimeHelpers.GetHashCode(terminal)}/{RuntimeHelpers.GetHashCode(container)}; {identity}; Ready={readyCount}/{view.IsReady}; opens/disposes={source.OpenCalls}/{channel.DisposeCount}; destroys page/view/element/native={pageDestroyed}/{viewDestroyed}/{elementDestroyed}/{nativeDestroyMessages}");
            void AssertIntact(string operation)
            {
                stage = operation;
                var current = Capture();
                Log(current);
                Assert.True(original == current && nativeDestroyMessages == 0 && elementDestroyed == 0 && viewDestroyed == 0 && pageDestroyed == 0,
                    $"Native lifetime gate failed during {operation}. Before: {original}; after: {current}; destruction events page/view/element/native={pageDestroyed}/{viewDestroyed}/{elementDestroyed}/{nativeDestroyMessages}; IsReady={view.IsReady}.");
                Assert.Same(terminal, GetTerminal(view));
                Assert.Same(container, FindVisual<TerminalContainer>(terminal));
                Assert.Same(element, Assert.Single(view.Controls.OfType<ElementHost>()));
                Assert.True(IsWindow(original.NativeHwnd));
                Assert.False(view.IsDisposed);
                Assert.Equal(0, viewDisposals);
                Assert.Equal(0, channel.DisposeCount);
                Assert.Equal(1, owner.ReservedCount);
                Assert.Equal(1, source.OpenCalls);
                Assert.Equal(1, readyCount);
                Assert.Equal(ShellSessionState.Open, session.State);
            }

            void AssertHistoryAndDisplay(string display)
            {
                var scrollbar = FindVisual<System.Windows.Controls.Primitives.ScrollBar>(terminal)!;
                Assert.True(scrollbar.Maximum > 0, "Seed must create real offscreen scrollback.");
                TerminalUserScroll(NativePointer(container), 0);
                Assert.Equal("HISTORY", SelectFirstLine(terminal, container));
                TerminalUserScroll(NativePointer(container), (int)scrollbar.Maximum);
                Assert.Equal(display, SelectFirstLine(terminal, container));
                output.WriteLine($"{stage}: retained scrollback HISTORY; display {display}; scroll maximum={scrollbar.Maximum}");
            }
        }
        finally
        {
            // Keep the normal Form-owned child disposal order even on a failed
            // gate; never destroy a renderer while live host focus can reach it.
            sourceForm.Dispose();
            destinationForm.Dispose();
            returnForm.Dispose();
            owner.DisposeAsync().AsTask().WaitAsync(ShellSessionTests.Deadline).GetAwaiter().GetResult();
            Application.DoEvents();
        }
    }

    private static Form CreateForm() => new()
    {
        ClientSize = new Size(800, 500), ShowInTaskbar = false,
        StartPosition = FormStartPosition.Manual, Left = -10000, Top = -10000
    };
    private static TabControl AddTabs(Form form)
    {
        var tabs = new TabControl { Dock = DockStyle.Fill };
        form.Controls.Add(tabs);
        return tabs;
    }
    private static TerminalControl GetTerminal(NativeTerminalView view) => (TerminalControl)Assert.Single(view.Controls.OfType<ElementHost>()).Child;
    private static IntPtr NativePointer(TerminalContainer container) => (IntPtr)typeof(TerminalContainer).GetField("terminal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(container)!;
    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var found = FindVisual<T>(VisualTreeHelper.GetChild(parent, i));
            if (found != null) return found;
        }
        return null;
    }
    private static string SelectFirstLine(TerminalControl terminal, TerminalContainer container)
    {
        // Native drag and selection query only: no system clipboard or pointer.
        var start = new IntPtr(2 | (2 << 16));
        NativeRendererTests.SendMessage(container.Handle, 0x0201, new IntPtr(1), start);
        NativeRendererTests.SendMessage(container.Handle, 0x0200, new IntPtr(1), new IntPtr(200 | (2 << 16)));
        NativeRendererTests.SendMessage(container.Handle, 0x0202, IntPtr.Zero, start);
        return terminal.GetSelectedText().TrimEnd();
    }
    private static void PumpUntil(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timeout.Elapsed < ShellSessionTests.Deadline, "Timed out waiting for the isolated native/channel fixture.");
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Application.DoEvents();
    }
    private sealed record NativeIdentity(IntPtr PageHwnd, IntPtr ViewHwnd, IntPtr ElementHwnd, IntPtr NativeHwnd, IntPtr NativeTerminal);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("Microsoft.Terminal.Control.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void TerminalUserScroll(IntPtr terminal, int viewTop);
}

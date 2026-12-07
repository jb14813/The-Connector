using System;
using System.Collections.Generic;
using System.Windows.Forms;
using TheConnectorApp.NativeShell;
using Xunit;

namespace TheConnectorApp.Tests.NativeShell;

[Collection("Native renderer desktop")]
public sealed class NativeTerminalViewTests
{
    // Dropping resize notifications while hidden without reporting on restoration
    // would leave the transport PTY at its old size while the renderer has resized.
    [StaFact]
    public void HiddenDimensionChangeReportsCurrentNativeSizeWhenShown()
    {
        using var view = new NativeTerminalView { Size = new System.Drawing.Size(600, 300) };
        using var form = new Form { ClientSize = new System.Drawing.Size(1000, 700), ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Left = -10000, Top = -10000 };
        var sizes = new List<(int Columns, int Rows)>();
        var input = new List<string>();
        var readyCount = 0;
        view.TerminalResized += (columns, rows) => sizes.Add((columns, rows));
        view.InputReceived += input.Add;
        view.Ready += (_, _) => readyCount++;
        form.Controls.Add(view);
        form.Show();
        Application.DoEvents();
        Assert.True(view.IsReady);
        Assert.NotEmpty(sizes);
        var originalSize = sizes[^1];

        view.Hide();
        view.Size = new System.Drawing.Size(900, 550);
        form.PerformLayout();
        view.PerformLayout();
        Application.DoEvents();
        sizes.Clear();

        view.Show();
        form.PerformLayout();
        view.PerformLayout();
        Application.DoEvents();
        Assert.NotEmpty(sizes);
        Assert.All(sizes, size => Assert.True(size.Columns > 0 && size.Rows > 0));
        Assert.NotEqual(originalSize, sizes[^1]);
        Assert.Equal(1, readyCount);

        // CUP clamps to the actual native viewport; DSR independently reports
        // its current rows/columns rather than echoing the callback under test.
        view.AppendOutput("\x1b[9999;9999H\x1b[6n");
        Application.DoEvents();
        var reply = Assert.Single(input);
        var position = System.Text.RegularExpressions.Regex.Match(reply, "^\u001b\\[(\\d+);(\\d+)R$");
        Assert.True(position.Success, "Expected a native cursor-position response.");
        var actualRows = int.Parse(position.Groups[1].Value);
        var actualColumns = int.Parse(position.Groups[2].Value);
        Assert.Equal((actualColumns, actualRows), sizes[^1]);
    }

    // Eager attachment loses startup output; reconnect-on-show clears retained output.
    [StaFact]
    public void ReadyAfterHwndCreationAndHiddenOutputSurvivesShow()
    {
        using var view = new NativeTerminalView();
        var terminal = view;
        Assert.False(terminal.IsReady);
        var readyCount = 0;
        var input = new List<string>();
        var sizes = new List<(int, int)>();
        terminal.Ready += (EventHandler)((_, _) => readyCount++);
        terminal.InputReceived += (Action<string>)(text => input.Add(text));
        terminal.TerminalResized += (Action<int, int>)((columns, rows) => sizes.Add((columns, rows)));
        using var form = new Form { Width = 800, Height = 500, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Left = -10000, Top = -10000 };
        view.Dock = DockStyle.Fill;
        form.Controls.Add(view);
        form.Show();
        Application.DoEvents();
        Assert.True((bool)terminal.IsReady);
        Assert.Equal(1, readyCount);
        terminal.AppendOutput("AB");
        view.Hide();
        terminal.AppendOutput("CD");
        view.Show();
        Application.DoEvents();
        terminal.AppendOutput("\x1b[6n");
        Application.DoEvents();
        Assert.Equal("\x1b[1;5R", string.Concat(input));
        Assert.Equal(1, readyCount);
        form.Width = 900;
        Application.DoEvents();
        Assert.NotEmpty(sizes);
        Assert.All(sizes, size => Assert.True(size.Item1 > 0 && size.Item2 > 0));
        input.Clear();
        terminal.AppendOutput("\x1b[6n"); // queued reply must be invalidated by disposal
        view.Dispose();
        terminal.AppendOutput("late\x1b[6n");
        Application.DoEvents();
        Assert.False((bool)terminal.IsReady);
        Assert.Empty(input);
    }

    [StaFact]
    public void OutputBeforeReadyIsRejectedRatherThanSilentlyLost()
    {
        using var view = new NativeTerminalView();
        Assert.Throws<InvalidOperationException>(() => view.AppendOutput("startup"));
    }

    [StaFact]
    public void OutputFromForeignThreadIsRejected()
    {
        using var view = new NativeTerminalView();
        Exception? error = null;
        var worker = new System.Threading.Thread(() =>
        {
            error = Record.Exception(() => view.AppendOutput("foreign"));
        });
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
        Assert.IsType<InvalidOperationException>(error);
    }
}

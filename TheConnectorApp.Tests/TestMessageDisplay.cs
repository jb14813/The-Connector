using System.Collections.Generic;
using System.Windows.Forms;
using TheConnectorApp.Modules.Infrastructure;

namespace TheConnectorApp.Tests;

internal sealed record TestMessageCall(
    IWin32Window? Owner,
    string Text,
    string Title,
    MessageBoxButtons Buttons,
    MessageBoxIcon Icon,
    bool TopMost,
    bool IsDialog);

internal sealed class TestMessageDisplay : IMessageDisplay
{
    public List<TestMessageCall> Calls { get; } = new();

    public void Show(
        IWin32Window? owner,
        string text,
        string title,
        MessageBoxButtons buttons,
        MessageBoxIcon icon,
        bool topMost)
    {
        Calls.Add(new TestMessageCall(owner, text, title, buttons, icon, topMost, IsDialog: false));
    }

    public DialogResult ShowDialog(
        IWin32Window? owner,
        string text,
        string title,
        MessageBoxButtons buttons,
        MessageBoxIcon icon,
        bool topMost)
    {
        Calls.Add(new TestMessageCall(owner, text, title, buttons, icon, topMost, IsDialog: true));
        return DialogResult.Cancel;
    }
}

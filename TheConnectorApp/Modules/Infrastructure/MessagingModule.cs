using System.Drawing;

namespace TheConnectorApp.Modules.Infrastructure;

/// <summary>
/// Abstraction for message display so MessagingModule doesn't depend on WinForms MessageBox.
/// The default implementation uses MessageBox.Show; tests inject an IMessageDisplay.
/// </summary>
internal interface IMessageDisplay
{
    void Show(IWin32Window? owner, string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon, bool topMost);
    DialogResult ShowDialog(IWin32Window? owner, string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon, bool topMost);
}

internal sealed class MessageBoxDisplay : IMessageDisplay
{
    public void Show(IWin32Window? owner, string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon, bool topMost)
        => ShowCore(owner, text, title, buttons, icon, topMost);

    public DialogResult ShowDialog(IWin32Window? owner, string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon, bool topMost)
        => ShowCore(owner, text, title, buttons, icon, topMost);

    private static DialogResult ShowCore(
        IWin32Window? owner,
        string text,
        string title,
        MessageBoxButtons buttons,
        MessageBoxIcon icon,
        bool topMost)
    {
        if (topMost)
        {
            return ShowTopMost(owner, text, title, buttons, icon);
        }

        return owner is null
            ? MessageBox.Show(text, title, buttons, icon)
            : MessageBox.Show(owner, text, title, buttons, icon);
    }

    private static DialogResult ShowTopMost(
        IWin32Window? owner,
        string text,
        string title,
        MessageBoxButtons buttons,
        MessageBoxIcon icon)
    {
        if (owner is Form ownerForm && !ownerForm.IsDisposed)
        {
            var previousTopMost = ownerForm.TopMost;
            try
            {
                if (ownerForm.WindowState == FormWindowState.Minimized)
                {
                    ownerForm.WindowState = FormWindowState.Normal;
                }

                ownerForm.TopMost = true;
                ownerForm.Activate();
                return MessageBox.Show(ownerForm, text, title, buttons, icon);
            }
            finally
            {
                if (!ownerForm.IsDisposed)
                {
                    ownerForm.TopMost = previousTopMost;
                }
            }
        }

        using var topMostOwner = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Size = new Size(1, 1),
            Location = new Point(-32000, -32000),
            TopMost = true
        };

        topMostOwner.Show();
        topMostOwner.Activate();
        return MessageBox.Show(topMostOwner, text, title, buttons, icon);
    }
}

internal sealed class MessagingModule
{
    private readonly SynchronizationContext? _syncContext;
    private readonly IMessageDisplay _display;
    private readonly Func<IWin32Window?>? _ownerProvider;

    public MessagingModule(
        SynchronizationContext? syncContext,
        IMessageDisplay? display = null,
        Func<IWin32Window?>? ownerProvider = null)
    {
        _syncContext = syncContext;
        _display = display ?? new MessageBoxDisplay();
        _ownerProvider = ownerProvider;
    }

    public void ShowError(string title, string text)
    {
        PostToUi(() => _display.Show(ResolveOwner(), text, title, MessageBoxButtons.OK, MessageBoxIcon.Error, topMost: false));
    }

    public void ShowInfo(string title, string text)
    {
        PostToUi(() => _display.Show(ResolveOwner(), text, title, MessageBoxButtons.OK, MessageBoxIcon.Information, topMost: false));
    }

    public void ShowWarning(string title, string text)
    {
        PostToUi(() => _display.Show(ResolveOwner(), text, title, MessageBoxButtons.OK, MessageBoxIcon.Warning, topMost: false));
    }

    public bool Confirm(string title, string text)
    {
        DialogResult result = DialogResult.Cancel;
        PostToUi(() =>
        {
            result = _display.ShowDialog(ResolveOwner(), text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, topMost: true);
        });
        return result == DialogResult.Yes;
    }

    public bool ConfirmWarning(string title, string text)
    {
        DialogResult result = DialogResult.Cancel;
        PostToUi(() =>
        {
            result = _display.ShowDialog(ResolveOwner(), text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, topMost: true);
        });
        return result == DialogResult.Yes;
    }

    private IWin32Window? ResolveOwner()
    {
        try
        {
            return _ownerProvider?.Invoke();
        }
        catch
        {
            return null;
        }
    }

    private void PostToUi(Action action)
    {
        if (_syncContext != null)
        {
            _syncContext.Send(_ => action(), null);
        }
        else
        {
            action();
        }
    }
}

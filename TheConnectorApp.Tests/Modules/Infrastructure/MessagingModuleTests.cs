using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Infrastructure;

public class MessagingModuleTests
{
    [Fact]
    public void ConfirmWarning_UsesOwnedTopMostDialog()
    {
        var owner = new FakeOwner();
        var display = new CapturingDisplay(DialogResult.Yes);
        var module = new MessagingModule(null, display, () => owner);

        var result = module.ConfirmWarning("SSH Host Key Changed", "Accept this key?");

        Assert.True(result);
        Assert.Same(owner, display.LastOwner);
        Assert.True(display.LastTopMost);
        Assert.Equal(MessageBoxButtons.YesNo, display.LastButtons);
        Assert.Equal(MessageBoxIcon.Warning, display.LastIcon);
    }

    [Theory]
    [InlineData("error", MessageBoxIcon.Error)]
    [InlineData("info", MessageBoxIcon.Information)]
    [InlineData("warning", MessageBoxIcon.Warning)]
    public void ShowMethods_NonTestMode_UseExactOwnedDisplayContract(
        string kind,
        MessageBoxIcon expectedIcon)
    {
        var owner = new FakeOwner();
        var display = new CapturingDisplay(DialogResult.None);
        var module = new MessagingModule(null, display, () => owner);

        switch (kind)
        {
            case "error":
                module.ShowError("Exact Title", "Exact Body");
                break;
            case "info":
                module.ShowInfo("Exact Title", "Exact Body");
                break;
            case "warning":
                module.ShowWarning("Exact Title", "Exact Body");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
        Assert.Collection(
            display.Calls,
            call => Assert.Equal(
                new DisplayCall(
                    owner,
                    "Exact Body",
                    "Exact Title",
                    MessageBoxButtons.OK,
                    expectedIcon,
                    TopMost: false,
                    IsDialog: false),
                call));
    }

    [Theory]
    [InlineData("question", DialogResult.Yes, true, MessageBoxIcon.Question)]
    [InlineData("question", DialogResult.No, false, MessageBoxIcon.Question)]
    [InlineData("question", DialogResult.Cancel, false, MessageBoxIcon.Question)]
    [InlineData("warning", DialogResult.Yes, true, MessageBoxIcon.Warning)]
    [InlineData("warning", DialogResult.No, false, MessageBoxIcon.Warning)]
    [InlineData("warning", DialogResult.Cancel, false, MessageBoxIcon.Warning)]
    public void ConfirmMethods_NonTestMode_MapDialogResultAndUseTopMostOwner(
        string kind,
        DialogResult dialogResult,
        bool expected,
        MessageBoxIcon expectedIcon)
    {
        var owner = new FakeOwner();
        var display = new CapturingDisplay(dialogResult);
        var module = new MessagingModule(null, display, () => owner);

        var result = kind == "warning"
            ? module.ConfirmWarning("Exact Title", "Exact Question")
            : module.Confirm("Exact Title", "Exact Question");

        Assert.Equal(expected, result);
        Assert.Collection(
            display.Calls,
            call => Assert.Equal(
                new DisplayCall(
                    owner,
                    "Exact Question",
                    "Exact Title",
                    MessageBoxButtons.YesNo,
                    expectedIcon,
                    TopMost: true,
                    IsDialog: true),
                call));
    }

    [Fact]
    public void ShowError_OwnerProviderThrows_UsesNullOwner()
    {
        var display = new CapturingDisplay(DialogResult.None);
        var module = new MessagingModule(
            null,
            display,
            () => throw new InvalidOperationException("owner unavailable"));

        module.ShowError("Title", "Body");

        var call = Assert.Single(display.Calls);
        Assert.Null(call.Owner);
    }

    [Fact]
    public void ShowInfo_WithSynchronizationContext_DispatchesExactlyOnce()
    {
        var syncContext = new InlineSendSynchronizationContext();
        bool displayedInsideSend = false;
        var display = new CapturingDisplay(
            DialogResult.None,
            () => displayedInsideSend = syncContext.InsideSend);
        var module = new MessagingModule(syncContext, display);

        module.ShowInfo("Title", "Body");

        Assert.Equal(1, syncContext.SendCalls);
        Assert.Single(display.Calls);
        Assert.True(displayedInsideSend);
    }

    private sealed class FakeOwner : IWin32Window
    {
        public IntPtr Handle => new(1234);
    }

    private sealed class CapturingDisplay : IMessageDisplay
    {
        private readonly DialogResult _dialogResult;
        private readonly Action? _onCall;

        public CapturingDisplay(DialogResult dialogResult, Action? onCall = null)
        {
            _dialogResult = dialogResult;
            _onCall = onCall;
        }

        public IWin32Window? LastOwner { get; private set; }
        public MessageBoxButtons? LastButtons { get; private set; }
        public MessageBoxIcon? LastIcon { get; private set; }
        public bool? LastTopMost { get; private set; }
        public List<DisplayCall> Calls { get; } = new();

        public void Show(IWin32Window? owner, string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon, bool topMost)
        {
            _onCall?.Invoke();
            LastOwner = owner;
            LastButtons = buttons;
            LastIcon = icon;
            LastTopMost = topMost;
            Calls.Add(new DisplayCall(owner, text, title, buttons, icon, topMost, IsDialog: false));
        }

        public DialogResult ShowDialog(IWin32Window? owner, string text, string title, MessageBoxButtons buttons, MessageBoxIcon icon, bool topMost)
        {
            _onCall?.Invoke();
            LastOwner = owner;
            LastButtons = buttons;
            LastIcon = icon;
            LastTopMost = topMost;
            Calls.Add(new DisplayCall(owner, text, title, buttons, icon, topMost, IsDialog: true));
            return _dialogResult;
        }
    }

    private sealed record DisplayCall(
        IWin32Window? Owner,
        string Text,
        string Title,
        MessageBoxButtons Buttons,
        MessageBoxIcon Icon,
        bool TopMost,
        bool IsDialog);

    private sealed class InlineSendSynchronizationContext : SynchronizationContext
    {
        public int SendCalls { get; private set; }
        public bool InsideSend { get; private set; }

        public override void Send(SendOrPostCallback d, object? state)
        {
            SendCalls++;
            InsideSend = true;
            try { d(state); }
            finally { InsideSend = false; }
        }
    }
}

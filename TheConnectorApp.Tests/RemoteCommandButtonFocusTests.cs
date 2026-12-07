using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using TheConnectorApp;
using TheConnectorApp.Modules;
using Xunit;

namespace TheConnectorApp.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WinFormsFocusTestCollection
{
    public const string Name = "WinFormsFocus";
}

[Collection(CredentialStoreTestCollection.Name)]
public sealed class RemoteCommandButtonFocusTests : IClassFixture<IsolatedRdpTrackingFixture>
{
    [StaFact(Timeout = 30_000)]
    public void CommandCompletes_WithoutUserMovingFocus_RestoresOriginalButton()
    {
        using var form = CreateOffscreenForm();
        var ccsReboot = GetButton(form, "ccsRebootButton");

        ApplyConnectedState(form, runningCommand: null);
        Focus(form, ccsReboot);

        ApplyConnectedState(form, RemoteCommandKind.CcsRestart);

        Assert.False(ccsReboot.Enabled);
        Assert.Null(form.ActiveControl);

        ApplyConnectedState(form, runningCommand: null);

        Assert.True(ccsReboot.Enabled);
        Assert.Same(ccsReboot, form.ActiveControl);
        Assert.True(ccsReboot.Focused);
    }

    [StaFact(Timeout = 30_000)]
    public void CommandCompletes_AfterUserMovesFocus_PreservesNewButton()
    {
        using var form = CreateOffscreenForm();
        var ccsReboot = GetButton(form, "ccsRebootButton");
        var sfcsReboot = GetButton(form, "sfcsRebootButton");

        ApplyConnectedState(form, runningCommand: null);
        Focus(form, ccsReboot);
        ApplyConnectedState(form, RemoteCommandKind.CcsRestart);

        Focus(form, sfcsReboot);
        ApplyConnectedState(form, runningCommand: null);

        Assert.True(ccsReboot.Enabled);
        Assert.Same(sfcsReboot, form.ActiveControl);
        Assert.True(sfcsReboot.Focused);
        Assert.False(ccsReboot.Focused);
    }

    private static Form1 CreateOffscreenForm()
    {
        var form = new Form1
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = false,
        };
        form.Show();
        form.Activate();
        Application.DoEvents();
        return form;
    }

    private static void ApplyConnectedState(Form1 form, RemoteCommandKind? runningCommand)
    {
        SetField(form, "_lastAppState", new AppState(
            ConnectionPhase.Connected,
            IsWindowsTail: false,
            HasTailSelected: true,
            OnlineButNotReady: false,
            SshConnected: true,
            CcsSftpAvailable: true,
            CcsFtpAvailable: true,
            VncReady: true,
            RunningRemoteCommand: runningCommand,
            QuickLinksBusy: false));
        Invoke(form, "UpdateSessionButtons");
        Application.DoEvents();
    }

    private static void Focus(Form1 form, Button button)
    {
        form.ActiveControl = button;
        Assert.True(button.Focus());
        Application.DoEvents();
        Assert.Same(button, form.ActiveControl);
        Assert.True(button.Focused);
    }

    private static Button GetButton(Form1 form, string fieldName) =>
        Assert.IsType<Button>(GetField(fieldName).GetValue(form));

    private static void SetField(Form1 form, string fieldName, object? value) =>
        GetField(fieldName).SetValue(form, value);

    private static FieldInfo GetField(string name) =>
        typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"Form1 field '{name}' was not found.");

    private static void Invoke(Form1 form, string methodName) =>
        (typeof(Form1).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 method '{methodName}' was not found."))
        .Invoke(form, null);
}

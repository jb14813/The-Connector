using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using TheConnectorApp;
using TheConnectorApp.CopyStations;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests;

[Collection(CredentialStoreTestCollection.Name)]
public sealed class Form1CopyStationsPageTests : IClassFixture<IsolatedRdpTrackingFixture>, IDisposable
{
    private readonly IDisposable _testScope = CredentialStore.UsePrefix($"TheConnector-Test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        foreach (var target in new[]
        {
            CredentialStore.TargetCopyStation, CredentialStore.TargetCopyRdp,
            CredentialStore.LegacyTargetCopySsh, CredentialStore.LegacyTargetCopyVnc
        })
        {
            try { CredentialStore.DeleteCredential(target); } catch { /* best effort */ }
        }

        _testScope.Dispose();
    }

    [StaFact(Timeout = 30_000)]
    public void ShowCopyStations_ShowsOnlyThatPage()
    {
        using var form = CreateOffscreenForm();

        Invoke(form, "ShowMode", UiModeValue("CopyStations"));

        Assert.True(Field<Panel>(form, "_copyStationsPanel").Visible);
        Assert.False(Control<Panel>(form, "credentialPanel").Visible);
        Assert.False(Control<Panel>(form, "mainPanel").Visible);
    }

    [StaFact(Timeout = 30_000)]
    public void CopyStationsPage_HasTheCopyStationAndOrganizationLoginsOnly()
    {
        using var form = CreateOffscreenForm();
        var panel = Field<Panel>(form, "_copyStationsPanel");

        var labels = panel.Controls.OfType<Label>().OrderBy(l => l.Top).Select(l => l.Text).ToArray();

        Assert.Equal(
            new[] { "Copy Station Username", "Copy Station Password", "Organization Username", "Organization Password" },
            labels);
        Assert.Equal(4, panel.Controls.OfType<TextBox>().Count());
        Assert.True(Field<TextBox>(form, "_copyStationPassBox").UseSystemPasswordChar);
        Assert.True(Field<TextBox>(form, "_copyRdpPassBox").UseSystemPasswordChar);
    }

    [StaFact(Timeout = 30_000)]
    public void OrganizationUsername_ShowsTheDomainAsHintText()
    {
        using var form = CreateOffscreenForm();

        Assert.Equal("@example.com", Field<TextBox>(form, "_copyRdpUserBox").PlaceholderText);
    }

    [StaFact(Timeout = 30_000)]
    public void ShowCopyStations_LoadsStoredValuesIntoTheBoxes()
    {
        CredentialStore.SaveCopyStation("lab", "lab-secret");
        CredentialStore.SaveCopyRdp("tech@example.com", "rdp-secret");
        using var form = CreateOffscreenForm();

        Invoke(form, "ShowMode", UiModeValue("CopyStations"));

        Assert.Equal("lab", Field<TextBox>(form, "_copyStationUserBox").Text);
        Assert.Equal("lab-secret", Field<TextBox>(form, "_copyStationPassBox").Text);
        Assert.Equal("tech@example.com", Field<TextBox>(form, "_copyRdpUserBox").Text);
        Assert.Equal("rdp-secret", Field<TextBox>(form, "_copyRdpPassBox").Text);
    }

    [StaFact(Timeout = 30_000)]
    public void Persist_SavesBothLogins()
    {
        using var form = CreateOffscreenForm();
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));
        Field<TextBox>(form, "_copyStationUserBox").Text = "lab";
        Field<TextBox>(form, "_copyStationPassBox").Text = "lab-secret";
        Field<TextBox>(form, "_copyRdpUserBox").Text = "tech@example.com";
        Field<TextBox>(form, "_copyRdpPassBox").Text = string.Empty;   // username-only is valid

        var saved = Invoke(form, "PersistCopyStationCredentials");

        Assert.True(Assert.IsType<bool>(saved));
        Assert.Equal("lab", CredentialStore.LoadCopyStation()?.Username);
        Assert.Equal("lab-secret", CredentialStore.LoadCopyStation()?.Password);
        Assert.Equal("tech@example.com", CredentialStore.LoadCopyRdp()?.Username);
        Assert.Equal(string.Empty, CredentialStore.LoadCopyRdp()?.Password);
    }

    [StaFact(Timeout = 30_000)]
    public void Persist_BlankBoxes_DeleteTheStoredLogins()
    {
        CredentialStore.SaveCopyStation("lab", "lab-secret");
        CredentialStore.SaveCopyRdp("tech@example.com", "rdp-secret");
        using var form = CreateOffscreenForm();
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));
        Field<TextBox>(form, "_copyStationUserBox").Text = string.Empty;
        Field<TextBox>(form, "_copyStationPassBox").Text = string.Empty;
        Field<TextBox>(form, "_copyRdpUserBox").Text = string.Empty;
        Field<TextBox>(form, "_copyRdpPassBox").Text = string.Empty;

        var saved = Invoke(form, "PersistCopyStationCredentials");

        // A blank Organization username is allowed: it means no Organization login.
        Assert.True(Assert.IsType<bool>(saved));
        Assert.Null(CredentialStore.LoadCopyStation());
        Assert.Null(CredentialStore.LoadCopyRdp());
    }

    [StaFact(Timeout = 30_000)]
    public void Persist_OrganizationUsernameWithoutTheDomain_IsNotSaved()
    {
        CredentialStore.SaveCopyRdp("old@example.com", "old-pass");
        using var form = CreateOffscreenForm();
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));
        Field<TextBox>(form, "_copyStationUserBox").Text = "lab";
        Field<TextBox>(form, "_copyStationPassBox").Text = "lab-secret";
        Field<TextBox>(form, "_copyRdpUserBox").Text = "tech";
        Field<TextBox>(form, "_copyRdpPassBox").Text = "new-pass";

        var saved = Invoke(form, "PersistCopyStationCredentials");

        Assert.False(Assert.IsType<bool>(saved));
        // The stored Organization login is left exactly as it was...
        Assert.Equal("old@example.com", CredentialStore.LoadCopyRdp()?.Username);
        Assert.Equal("old-pass", CredentialStore.LoadCopyRdp()?.Password);
        // ...while the valid Copy Station login is still saved.
        Assert.Equal("lab", CredentialStore.LoadCopyStation()?.Username);
    }

    [StaFact(Timeout = 30_000)]
    public void SaveButton_WithAnOrganizationUsernameMissingTheDomain_StaysOnThePageAndSaysWhy()
    {
        AssertLeavingIsRefused("_copyStationsSaveButton");
    }

    [StaFact(Timeout = 30_000)]
    public void BackButton_WithAnOrganizationUsernameMissingTheDomain_StaysOnThePageAndSaysWhy()
    {
        AssertLeavingIsRefused("_copyStationsBackButton");
    }

    [StaFact(Timeout = 30_000)]
    public void SaveButton_WithAnOrganizationUsername_SavesAndReturnsToMain()
    {
        using var form = CreateOffscreenForm();
        var display = UseTestMessages(form);
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));
        Field<TextBox>(form, "_copyRdpUserBox").Text = "tech@example.com";

        Field<Button>(form, "_copyStationsSaveButton").PerformClick();

        Assert.True(Control<Panel>(form, "mainPanel").Visible);
        Assert.False(Field<Panel>(form, "_copyStationsPanel").Visible);
        Assert.Empty(display.Calls);
        Assert.Equal("tech@example.com", CredentialStore.LoadCopyRdp()?.Username);
    }

    [StaFact(Timeout = 30_000)]
    public void CurrentCopyStationCredentials_ReadsTheBoxes()
    {
        using var form = CreateOffscreenForm();
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));
        Field<TextBox>(form, "_copyStationUserBox").Text = "lab";
        Field<TextBox>(form, "_copyStationPassBox").Text = "lab-secret";
        Field<TextBox>(form, "_copyRdpUserBox").Text = "tech@example.com";
        Field<TextBox>(form, "_copyRdpPassBox").Text = "rdp-secret";

        var creds = Assert.IsType<CopyStationCredentials>(Invoke(form, "CurrentCopyStationCredentials"));

        Assert.Equal("lab", creds.StationUser);
        Assert.Equal("lab-secret", creds.StationPassword);
        Assert.Equal("tech@example.com", creds.RdpUser);
        Assert.Equal("rdp-secret", creds.RdpPassword);
    }

    [StaFact(Timeout = 30_000)]
    public void BackButton_ReturnsToMain()
    {
        using var form = CreateOffscreenForm();
        var display = UseTestMessages(form);
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));

        Field<Button>(form, "_copyStationsBackButton").PerformClick();

        Assert.True(Control<Panel>(form, "mainPanel").Visible);
        Assert.False(Field<Panel>(form, "_copyStationsPanel").Visible);
        Assert.Empty(display.Calls);
    }

    // ---- helpers ----

    // Save and Back must both refuse to leave while the Organization username
    // lacks the domain, say why, and store nothing for Organization.
    private static void AssertLeavingIsRefused(string buttonField)
    {
        using var form = CreateOffscreenForm();
        var display = UseTestMessages(form);
        Invoke(form, "ShowMode", UiModeValue("CopyStations"));
        Field<TextBox>(form, "_copyRdpUserBox").Text = "tech";
        Field<TextBox>(form, "_copyRdpPassBox").Text = "rdp-secret";

        Field<Button>(form, buttonField).PerformClick();

        Assert.True(Field<Panel>(form, "_copyStationsPanel").Visible);
        Assert.False(Control<Panel>(form, "mainPanel").Visible);
        var message = Assert.Single(display.Calls);
        Assert.Contains("@example.com", message.Text);
        Assert.Null(CredentialStore.LoadCopyRdp());
    }

    // Form1 builds its own MessagingModule over real MessageBoxes; swap in the
    // recording display so no test ever opens a modal dialog.
    private static TestMessageDisplay UseTestMessages(Form1 form)
    {
        var display = new TestMessageDisplay();
        (typeof(Form1).GetField("_messagingModule", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Form1 field '_messagingModule' was not found."))
            .SetValue(form, new MessagingModule(null, display));
        return display;
    }

    private static Form1 CreateOffscreenForm()
    {
        var form = new Form1
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = true
        };
        form.Show();
        Application.DoEvents();
        return form;
    }

    // UiMode is a private nested enum; build its value by name.
    private static object UiModeValue(string name)
    {
        var type = typeof(Form1).GetNestedType("UiMode", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Form1.UiMode was not found.");
        return Enum.Parse(type, name);
    }

    private static T Field<T>(Form1 form, string name) =>
        (T)(typeof(Form1).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 field '{name}' was not found.")).GetValue(form)!;

    private static T Control<T>(Form1 form, string name) where T : System.Windows.Forms.Control => Field<T>(form, name);

    private static object? Invoke(Form1 form, string method, params object[] args) =>
        (typeof(Form1).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Form1 method '{method}' was not found."))
            .Invoke(form, args);
}

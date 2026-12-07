using TheConnectorApp.CopyStations;
using Xunit;

namespace TheConnectorApp.Tests;

// Pure routing rules from spec sections 5.3 and 7.2. No WinForms involved.
public sealed class CopyStationLaunchPolicyTests
{
    private const string OrganizationUser = "tech@example.com";

    private static CopyStationCredentials Creds(
        string? stationUser = null, string? stationPassword = null,
        string? rdpUser = null, string? rdpPassword = null) =>
        new(stationUser, stationPassword, rdpUser, rdpPassword);

    [Fact]
    public void PlanRdp_BothSet_SkipsThePromptAndPersistsTermsrv()
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: OrganizationUser, rdpPassword: "secret"));

        Assert.Equal(OrganizationUser, plan.Username);
        Assert.Equal("secret", plan.Password);
        Assert.False(plan.PromptForCredentials);
        Assert.True(plan.PersistTermsrvCredential);
    }

    [Fact]
    public void PlanRdp_UsernameOnly_PromptsWithTheUsernameEmbedded()
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: OrganizationUser));

        Assert.Equal(OrganizationUser, plan.Username);
        Assert.Equal(string.Empty, plan.Password);
        Assert.True(plan.PromptForCredentials);
        Assert.False(plan.PersistTermsrvCredential);
    }

    [Fact]
    public void PlanRdp_PasswordOnly_DropsThePasswordAndPrompts()
    {
        // A TERMSRV entry without a username is unusable, so a password with no
        // username is treated as no credential at all (spec section 5.3).
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpPassword: "secret"));

        Assert.Equal(string.Empty, plan.Username);
        Assert.Equal(string.Empty, plan.Password);
        Assert.True(plan.PromptForCredentials);
        Assert.False(plan.PersistTermsrvCredential);
    }

    [Fact]
    public void PlanRdp_BothBlank_PromptsForEverything()
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds());

        Assert.Equal(string.Empty, plan.Username);
        Assert.Equal(string.Empty, plan.Password);
        Assert.True(plan.PromptForCredentials);
        Assert.False(plan.PersistTermsrvCredential);
    }

    [Fact]
    public void PlanRdp_IgnoresTheCopyStationLogin()
    {
        // RDP signs in with the Organization account; the Copy Station login is
        // for SSH and VNC only.
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(stationUser: "lab", stationPassword: "lab-secret"));

        Assert.Equal(string.Empty, plan.Username);
        Assert.Equal(string.Empty, plan.Password);
        Assert.True(plan.PromptForCredentials);
    }

    [Fact]
    public void PlanRdp_UsernameWithoutTheOrganizationDomain_CountsAsBlank()
    {
        // The page refuses to save such a name, and one typed but not saved
        // must not reach mstsc either: Windows prompts for the SSO login.
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: "tech", rdpPassword: "secret"));

        Assert.Equal(string.Empty, plan.Username);
        Assert.Equal(string.Empty, plan.Password);
        Assert.True(plan.PromptForCredentials);
        Assert.False(plan.PersistTermsrvCredential);
    }

    [Fact]
    public void PlanRdp_AcceptsTheDomainInAnyCase()
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: "Tech@Organization.COM", rdpPassword: "secret"));

        Assert.Equal("Tech@Organization.COM", plan.Username);
        Assert.False(plan.PromptForCredentials);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(OrganizationUser, null)]
    [InlineData(null, "secret")]
    [InlineData(OrganizationUser, "secret")]
    public void PlanRdp_NeverPersistsAircraftCredentialsAndNeverMapsDrives(string? user, string? password)
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: user, rdpPassword: password));

        Assert.False(plan.PersistAircraftRdpCredentials);
        Assert.False(plan.MapAllDrives);
        Assert.Empty(plan.ExtraFolders);
    }

    [Theory]
    [InlineData("   ", "secret")]
    [InlineData(OrganizationUser, "   ")]
    public void PlanRdp_WhitespaceCountsAsBlank(string user, string password)
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: user, rdpPassword: password));

        Assert.True(plan.PromptForCredentials);
        Assert.False(plan.PersistTermsrvCredential);
    }

    [Fact]
    public void PlanRdp_TrimsTheUsername()
    {
        var plan = CopyStationLaunchPolicy.PlanRdp(Creds(rdpUser: "  tech@example.com  ", rdpPassword: "secret"));

        Assert.Equal(OrganizationUser, plan.Username);
    }

    [Theory]
    [InlineData("tech@example.com")]
    [InlineData("Tech@Organization.COM")]
    [InlineData("  tech@example.com  ")]
    public void OrganizationUsername_EndingInTheDomain_IsValid(string username)
    {
        Assert.True(OrganizationLogin.IsValidUsername(username));
    }

    [Theory]
    [InlineData("tech")]
    [InlineData("DEMO\\tech")]
    [InlineData("@example.com")]
    [InlineData("tech@organization.co")]
    [InlineData("tech@gmail.com")]
    [InlineData("tech@example.com.au")]
    public void OrganizationUsername_NotEndingInTheDomain_IsInvalid(string username)
    {
        Assert.False(OrganizationLogin.IsValidUsername(username));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void OrganizationUsername_Blank_IsNotAUsername(string? username)
    {
        // Blank means "no Organization login saved"; the page allows it, but it is
        // never a username to hand to mstsc.
        Assert.False(OrganizationLogin.IsValidUsername(username));
    }

    [Fact]
    public void SshCredentials_BothSet_ReturnsThePair()
    {
        var pair = CopyStationLaunchPolicy.SshCredentials(Creds(stationUser: "  lab  ", stationPassword: "lab-secret"));

        Assert.Equal("lab", pair?.User);
        Assert.Equal("lab-secret", pair?.Password);
    }

    [Theory]
    [InlineData(null, "lab-secret")]
    [InlineData("lab", null)]
    [InlineData("", "lab-secret")]
    [InlineData("lab", "")]
    [InlineData("  ", "lab-secret")]
    public void SshCredentials_EitherBlank_ReturnsNull(string? user, string? password)
    {
        Assert.Null(CopyStationLaunchPolicy.SshCredentials(Creds(stationUser: user, stationPassword: password)));
    }

    [Fact]
    public void SshCredentials_IgnoresTheOrganizationLogin()
    {
        Assert.Null(CopyStationLaunchPolicy.SshCredentials(Creds(rdpUser: OrganizationUser, rdpPassword: "rdp-secret")));
    }

    [Fact]
    public void VncCredentials_PasswordOnly_ReturnsANullUsername()
    {
        var pair = CopyStationLaunchPolicy.VncCredentials(Creds(stationPassword: "lab-secret"));

        Assert.Null(pair?.User);
        Assert.Equal("lab-secret", pair?.Password);
    }

    [Fact]
    public void VncCredentials_UsernameAndPassword_ReturnsBothTrimmed()
    {
        var pair = CopyStationLaunchPolicy.VncCredentials(Creds(stationUser: " lab ", stationPassword: "lab-secret"));

        Assert.Equal("lab", pair?.User);
        Assert.Equal("lab-secret", pair?.Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void VncCredentials_BlankPassword_ReturnsNull(string? password)
    {
        Assert.Null(CopyStationLaunchPolicy.VncCredentials(Creds(stationUser: "lab", stationPassword: password)));
    }

    [Fact]
    public void SshAndVnc_UseTheSameCopyStationLogin()
    {
        var creds = Creds(stationUser: "lab", stationPassword: "lab-secret", rdpUser: OrganizationUser, rdpPassword: "rdp-secret");

        var ssh = CopyStationLaunchPolicy.SshCredentials(creds);
        var vnc = CopyStationLaunchPolicy.VncCredentials(creds);

        Assert.Equal("lab", ssh?.User);
        Assert.Equal("lab-secret", ssh?.Password);
        Assert.Equal("lab", vnc?.User);
        Assert.Equal("lab-secret", vnc?.Password);
    }
}

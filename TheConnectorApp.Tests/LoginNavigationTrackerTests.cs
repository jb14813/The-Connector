using System;
using System.Threading.Tasks;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests;

// The hidden login WebView may still be loading the previous page (the
// post-login landing page of the warmup or of the last launch) when a fresh
// login navigation starts. WebView2 then reports the cancelled navigation as
// NavigationCompleted(IsSuccess=false) first. The tracker must wait for the
// login navigation's own completion and ignore every other navigation.
public class LoginNavigationTrackerTests
{
    private static readonly Uri Login = new("https://login.assetpanda.com/users/sign_in");

    [Fact]
    public async Task CompletionOfAnEarlierNavigation_IsIgnored()
    {
        var tracker = new LoginNavigationTracker(Login);
        tracker.OnNavigationStarting(Login.ToString(), navigationId: 7, isRedirected: false);

        // The cancelled landing-page navigation (a different id) completes first.
        Assert.False(tracker.OnNavigationCompleted(navigationId: 3, isSuccess: false));
        Assert.False(tracker.Completed.IsCompleted);

        Assert.True(tracker.OnNavigationCompleted(navigationId: 7, isSuccess: true));
        Assert.True(tracker.Completed.IsCompleted);
        Assert.True(await tracker.Completed);
    }

    [Fact]
    public void CompletionBeforeTheLoginNavigationStarted_IsIgnored()
    {
        var tracker = new LoginNavigationTracker(Login);

        // No NavigationStarting for the login yet: this completion belongs to
        // whatever the WebView was loading before.
        Assert.False(tracker.OnNavigationCompleted(navigationId: 3, isSuccess: false));
        Assert.False(tracker.Completed.IsCompleted);
    }

    [Fact]
    public async Task RedirectKeepsTheLoginNavigationId()
    {
        var tracker = new LoginNavigationTracker(Login);
        tracker.OnNavigationStarting(Login.ToString(), navigationId: 7, isRedirected: false);
        // A server redirect raises NavigationStarting again with the same id.
        tracker.OnNavigationStarting("https://login.assetpanda.com/", navigationId: 7, isRedirected: true);

        Assert.True(tracker.OnNavigationCompleted(navigationId: 7, isSuccess: true));
        Assert.True(await tracker.Completed);
    }

    [Fact]
    public async Task StartOfAnUnrelatedNavigation_IsNotTracked()
    {
        var tracker = new LoginNavigationTracker(Login);
        // The previous page starts a navigation of its own before the login one.
        tracker.OnNavigationStarting("https://login.assetpanda.com/dashboard", navigationId: 4, isRedirected: false);
        tracker.OnNavigationStarting(Login.ToString(), navigationId: 7, isRedirected: false);

        Assert.False(tracker.OnNavigationCompleted(navigationId: 4, isSuccess: true));
        Assert.False(tracker.Completed.IsCompleted);
        Assert.True(tracker.OnNavigationCompleted(navigationId: 7, isSuccess: false));
        Assert.False(await tracker.Completed);
    }

    // Parking the hidden WebView between logins (v8.1.2) tracks the blank
    // page's navigation the same way.
    [Fact]
    public void TracksTheBlankParkingPage()
    {
        var tracker = new LoginNavigationTracker(WebViewSessionBase.ParkingPage);
        tracker.OnNavigationStarting("about:blank", navigationId: 11, isRedirected: false);

        Assert.True(tracker.OnNavigationCompleted(navigationId: 11, isSuccess: true));
    }

    [Theory]
    [InlineData("about:blank", true)]
    [InlineData("https://login.assetpanda.com/users/sign_in", false)]
    [InlineData("about:srcdoc", false)]
    public void IsParkingPage_OnlyForTheBlankPage(string uri, bool expected)
    {
        Assert.Equal(expected, WebViewSessionBase.IsParkingPage(new Uri(uri)));
    }

    [Fact]
    public void IsParkingPage_RejectsNullAndRelative()
    {
        Assert.False(WebViewSessionBase.IsParkingPage(null));
        Assert.False(WebViewSessionBase.IsParkingPage(new Uri("/blank", UriKind.Relative)));
    }

    [Fact]
    public void UriMatchIgnoresCase()
    {
        var tracker = new LoginNavigationTracker(Login);
        tracker.OnNavigationStarting("HTTPS://LOGIN.ASSETPANDA.COM/users/sign_in", navigationId: 9, isRedirected: false);

        Assert.True(tracker.OnNavigationCompleted(navigationId: 9, isSuccess: true));
    }
}

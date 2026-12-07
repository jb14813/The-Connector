namespace TheConnectorApp.Services;

/// <summary>
/// Follows one navigation of the hidden login WebView from its
/// NavigationStarting to its own NavigationCompleted.
/// </summary>
/// <remarks>
/// 2026-10-07 (v8.1.1): the hidden WebView may still be loading the previous
/// page (the post-login landing page of the warmup or of the last launch)
/// when the next fresh login starts. Starting the login navigation cancels
/// that load, and WebView2 reports the cancelled navigation as
/// NavigationCompleted(IsSuccess=false) before the login page completes.
/// Waiting for the first completion therefore failed the login, and the
/// launch was skipped without a window, whenever a click came within a second
/// or two of the previous one. WebView2 gives every navigation an id that its
/// redirects keep, so the tracker waits for the login navigation's own id and
/// ignores every other completion.
/// </remarks>
internal sealed class LoginNavigationTracker
{
    // The page whose navigation is tracked.
    private readonly Uri _target;
    // The id WebView2 gave the login navigation, once its NavigationStarting
    // has been seen; null until then.
    private ulong? _navigationId;
    // Completes with the login navigation's IsSuccess.
    private readonly TaskCompletionSource<bool> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LoginNavigationTracker(Uri target)
    {
        _target = target;
    }

    /// <summary>Completes with IsSuccess when the tracked navigation completes.</summary>
    public Task<bool> Completed => _completion.Task;

    /// <summary>
    /// Feed every NavigationStarting of the WebView here. The first start of
    /// the target page that is not a redirect becomes the tracked navigation.
    /// </summary>
    public void OnNavigationStarting(string? uri, ulong navigationId, bool isRedirected)
    {
        // Already tracking, or a redirect (redirects keep their navigation's
        // id, so they never identify a new navigation).
        if (_navigationId.HasValue || isRedirected) return;
        // Uri equality ignores scheme and host case, the way WebView2 may
        // report them, and compares the path as given.
        if (Uri.TryCreate(uri, UriKind.Absolute, out var started) && started == _target)
        {
            _navigationId = navigationId;
        }
    }

    /// <summary>
    /// Feed every NavigationCompleted of the WebView here. Returns true when
    /// the completion belongs to the tracked navigation; every other
    /// completion (an earlier page's, cancelled or not) is ignored.
    /// </summary>
    public bool OnNavigationCompleted(ulong navigationId, bool isSuccess)
    {
        // A null id (no start seen yet) never matches.
        if (_navigationId != navigationId) return false;
        _completion.TrySetResult(isSuccess);
        return true;
    }
}

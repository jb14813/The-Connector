using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class WebViewSessionBaseTests
{
    [Theory]
    [InlineData("https://login.assetpanda.com/users/sign_in", true)]
    [InlineData("https://sub.example.com/login", true)]
    [InlineData("https://attacker.example/login", false)]
    [InlineData("https://assetpanda.com.attacker.example/login", false)]
    [InlineData("http://login.assetpanda.com/users/sign_in", false)]
    [InlineData("data:text/html,<input type=password>", false)]
    public void IsCredentialInjectionTargetAllowed_RequiresHttpsAllowlistedNavigation(
        string currentUrl,
        bool expected)
    {
        var allowed = new[] { "assetpanda.com", "example.com" };

        var actual = WebViewSessionBase.IsCredentialInjectionTargetAllowed(
            new Uri(currentUrl),
            allowed);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void IsCredentialInjectionTargetAllowed_MissingNavigation_IsRejected()
    {
        Assert.False(WebViewSessionBase.IsCredentialInjectionTargetAllowed(
            currentUri: null,
            allowedDomains: ["assetpanda.com"]));
    }

    [Fact]
    public void IsCredentialInjectionTargetAllowed_MissingAllowlist_IsRejected()
    {
        Assert.False(WebViewSessionBase.IsCredentialInjectionTargetAllowed(
            new Uri("https://login.assetpanda.com/users/sign_in"),
            allowedDomains: null));
    }

    [Fact(Timeout = 10_000)]
    public async Task SubmitLoginScript_RevalidatesEveryAttemptAndExecutesGuardedPayload()
    {
        using var session = new TestSession(null);
        var allowed = new[] { "assetpanda.com", "example.com" };
        var currentUri = new Uri("https://login.assetpanda.com/users/sign_in");
        const string payload =
            "(function(){ globalThis.__credentialPayload = 'secret-value'; return true; })();";
        var executedScripts = new List<string>();

        var submitted = await session.SubmitLoginScriptForTestAsync(
            currentUri: () => currentUri,
            executeScriptAsync: script =>
            {
                executedScripts.Add(script);
                currentUri = new Uri("https://attacker.example/login");
                return Task.FromResult("false");
            },
            script: payload,
            allowedDomains: allowed);

        Assert.False(submitted);
        var executed = Assert.Single(executedScripts);
        Assert.NotEqual(payload, executed);
        Assert.Contains("\"assetpanda.com\"", executed, StringComparison.Ordinal);
        var guardIndex = executed.IndexOf("location.protocol", StringComparison.Ordinal);
        var payloadIndex = executed.IndexOf("globalThis.__credentialPayload", StringComparison.Ordinal);
        Assert.True(guardIndex >= 0);
        Assert.True(payloadIndex > guardIndex);
    }

    [Fact(Timeout = 10_000)]
    public async Task RunOnUiAsync_DisposeBeforeQueuedCallback_SuppressesAction()
    {
        var syncContext = new QueuedSynchronizationContext();
        var session = new TestSession(syncContext);
        var calls = 0;

        var queued = session.QueueAsync(() => calls++);
        Assert.Equal(1, syncContext.PendingCount);

        session.Dispose();
        syncContext.Drain();

        await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, calls);
    }

    [Fact(Timeout = 10_000)]
    public async Task RunOnUiAsync_ResetBeforeQueuedCallback_SuppressesOnlyStaleAction()
    {
        var syncContext = new QueuedSynchronizationContext();
        using var session = new TestSession(syncContext);
        var calls = 0;

        var stale = session.QueueAsync(() => calls++);
        session.Reset();
        syncContext.Drain();
        await stale.WaitAsync(TimeSpan.FromSeconds(5));

        var current = session.QueueAsync(() => calls++);
        syncContext.Drain();
        await current.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, calls);

        session.Dispose();
        syncContext.Drain();
    }

    [Theory(Timeout = 10_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitForLoginAsync_LifecycleInvalidatedWhileLoginCheckPending_SuppressesStaleSuccess(
        bool disposeSession)
    {
        var session = new TestSession(null);
        var loginCheckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoginCheck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.IsLoggedIn = async () =>
        {
            loginCheckEntered.TrySetResult();
            return await releaseLoginCheck.Task;
        };
        session.ProbeSession = () => Task.FromResult(true);
        session.CookieExpiry = () => Task.FromResult<DateTime?>(DateTime.UtcNow.AddHours(1));

        var login = session.WaitForLoginForTestAsync();
        try
        {
            await loginCheckEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            if (disposeSession) session.Dispose();
            else session.Reset();
            releaseLoginCheck.TrySetResult(true);
            await login.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(session.IsReady);
            Assert.Null(session.NextCookieExpiryUtc);
            Assert.Equal(0, session.LoginSuccessCalls);

            if (!disposeSession)
            {
                session.IsLoggedIn = () => Task.FromResult(true);
                await session.WaitForLoginForTestAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(session.IsReady);
                Assert.NotNull(session.NextCookieExpiryUtc);
                Assert.Equal(1, session.LoginSuccessCalls);
            }
        }
        finally
        {
            releaseLoginCheck.TrySetResult(false);
            try { await login.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary failure */ }
            session.Dispose();
        }
    }

    [Fact(Timeout = 10_000)]
    public async Task EnsureSessionAsync_DisposeWhileSecondCallWaitsForLoginGate_DrainsBothCalls()
    {
        var syncContext = new QueuedSynchronizationContext();
        var session = new TestSession(syncContext);
        var first = session.EnsureSessionAsync(null!, force: true);
        Task? second = null;

        try
        {
            Assert.Equal(1, syncContext.PendingCount);
            second = session.EnsureSessionAsync(null!, force: true);
            Assert.False(second.IsCompleted);

            session.Dispose();
            syncContext.Drain();

            await first.WaitAsync(TimeSpan.FromSeconds(5));
            await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(session.IsReady);
        }
        finally
        {
            session.Dispose();
            syncContext.Drain();
            if (first.IsCompleted)
            {
                try { await first; }
                catch { /* preserve the primary failure */ }
            }
            if (second?.IsCompleted == true)
            {
                try { await second; }
                catch { /* preserve the primary failure */ }
            }
        }
    }

    [Theory(Timeout = 10_000)]
    [InlineData("probe")]
    [InlineData("expiry")]
    public async Task WaitForLoginAsync_ResetWhileLaterVerificationPending_DoesNotPublishStaleSuccess(
        string pendingBoundary)
    {
        var session = new TestSession(null);
        var boundaryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBoundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.IsLoggedIn = () => Task.FromResult(true);

        if (pendingBoundary == "probe")
        {
            session.ProbeSession = async () =>
            {
                boundaryEntered.TrySetResult();
                await releaseBoundary.Task;
                return true;
            };
            session.CookieExpiry = () => Task.FromResult<DateTime?>(DateTime.UtcNow.AddHours(1));
        }
        else
        {
            session.ProbeSession = () => Task.FromResult(true);
            session.CookieExpiry = async () =>
            {
                boundaryEntered.TrySetResult();
                await releaseBoundary.Task;
                return DateTime.UtcNow.AddHours(1);
            };
        }

        var login = session.WaitForLoginForTestAsync();
        try
        {
            await boundaryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Reset();
            releaseBoundary.TrySetResult();
            await login.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(session.IsReady);
            Assert.Null(session.NextCookieExpiryUtc);
            Assert.Equal(0, session.LoginSuccessCalls);
        }
        finally
        {
            releaseBoundary.TrySetResult();
            try { await login.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary failure */ }
            session.Dispose();
        }
    }

    [StaFact(Timeout = 10_000)]
    public async Task EnsureSessionAsync_ResetAfterUiAdmission_DoesNotPublishStaleWebView()
    {
        var syncContext = new QueuedSynchronizationContext();
        var session = new TestSession(syncContext);
        var publicationAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeWebViewPublicationForTest = () =>
        {
            publicationAdmitted.TrySetResult();
            resetCompleted.Task.GetAwaiter().GetResult();
        };

        var reset = Task.Run(async () =>
        {
            await publicationAdmitted.Task;
            try { session.Reset(); }
            finally { resetCompleted.TrySetResult(); }
        });
        var ensure = session.EnsureSessionAsync(null!, force: true);

        try
        {
            Assert.Equal(1, syncContext.PendingCount);
            syncContext.Drain();

            await reset.WaitAsync(TimeSpan.FromSeconds(5));
            await ensure.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(session.HasWebView);
        }
        finally
        {
            publicationAdmitted.TrySetResult();
            resetCompleted.TrySetResult();
            session.Dispose();
            syncContext.Drain();
            try { await reset.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary failure */ }
            try { await ensure.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary failure */ }
        }
    }

    [StaFact(Timeout = 10_000)]
    public async Task EnsureSessionAsync_CallerCancellationStillPropagatesWhenResetInvalidatesSession()
    {
        var syncContext = new QueuedSynchronizationContext();
        var session = new TestSession(syncContext);
        using var cts = new CancellationTokenSource();
        var publicationAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeWebViewPublicationForTest = () =>
        {
            publicationAdmitted.TrySetResult();
            resetCompleted.Task.GetAwaiter().GetResult();
            cts.Token.ThrowIfCancellationRequested();
        };

        var reset = Task.Run(async () =>
        {
            await publicationAdmitted.Task;
            try
            {
                session.Reset();
                cts.Cancel();
            }
            finally { resetCompleted.TrySetResult(); }
        });
        var ensure = session.EnsureSessionAsync(null!, force: true, cts.Token);

        try
        {
            Assert.Equal(1, syncContext.PendingCount);
            syncContext.Drain();

            await reset.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ensure.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(cts.IsCancellationRequested);
            Assert.False(session.HasWebView);
        }
        finally
        {
            publicationAdmitted.TrySetResult();
            resetCompleted.TrySetResult();
            session.Dispose();
            syncContext.Drain();
            try { await reset.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* preserve the primary failure */ }
            try { await ensure.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* expected cancellation or preserve the primary failure */ }
        }
    }

    private sealed class TestSession(SynchronizationContext? syncContext)
        : WebViewSessionBase(syncContext, "unused")
    {
        public Func<Task<bool>> IsLoggedIn { get; set; } = () => Task.FromResult(false);
        public Func<Task<bool>> ProbeSession { get; set; } = () => Task.FromResult(false);
        public Func<Task<DateTime?>> CookieExpiry { get; set; } = () => Task.FromResult<DateTime?>(null);
        public int LoginSuccessCalls { get; private set; }
        public bool HasWebView => WebView is not null;

        public Task QueueAsync(Action action) =>
            RunOnUiAsync(() =>
            {
                action();
                return Task.CompletedTask;
            });

        public Task WaitForLoginForTestAsync() => WaitForLoginAsync();

        public Task<bool> SubmitLoginScriptForTestAsync(
            Func<Uri?> currentUri,
            Func<string, Task<string>> executeScriptAsync,
            string script,
            IReadOnlyList<string> allowedDomains) =>
            TrySubmitLoginScriptForTestAsync(
                currentUri,
                executeScriptAsync,
                script,
                allowedDomains);

        protected override Uri GetLoginUri() => new("https://example.test");
        protected override string BuildLoginScript() => string.Empty;
        protected override Task<bool> IsLoggedInAsync() => IsLoggedIn();
        protected override Task<bool> ProbeSessionAsync() => ProbeSession();
        protected override Task<DateTime?> GetEarliestCookieExpiryAsync() => CookieExpiry();
        public override Task<List<CookiePayload>> CollectCookiesAsync() => Task.FromResult(new List<CookiePayload>());
        protected override void OnLoginSuccess() => LoginSuccessCalls++;
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _callbacks = new();

        public int PendingCount => _callbacks.Count;

        public override void Post(SendOrPostCallback d, object? state) =>
            _callbacks.Enqueue((d, state));

        public void Drain()
        {
            while (_callbacks.Count > 0)
            {
                var (callback, state) = _callbacks.Dequeue();
                callback(state);
            }
        }
    }
}

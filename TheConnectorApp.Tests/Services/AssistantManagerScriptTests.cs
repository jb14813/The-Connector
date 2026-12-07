using System;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class AssistantManagerScriptTests
{
    [Fact]
    public void BuildFlightAwareAdBlockScript_GuardsMutationToHttpsFlightAwareOrigin()
    {
        var script = AssistantManager.BuildFlightAwareAdBlockScript();

        var schemeGuard = script.IndexOf("location.protocol === 'https:'", StringComparison.Ordinal);
        var hostGuard = script.IndexOf("host === domain || host.endsWith('.' + domain)", StringComparison.Ordinal);
        var mutation = script.IndexOf("document.createElement('style')", StringComparison.Ordinal);

        Assert.Contains("[\"flightaware.com\"]", script, StringComparison.Ordinal);
        Assert.InRange(schemeGuard, 0, mutation - 1);
        Assert.InRange(hostGuard, 0, mutation - 1);
        Assert.DoesNotContain("host.includes('flightaware.com')", script, StringComparison.Ordinal);
    }
}

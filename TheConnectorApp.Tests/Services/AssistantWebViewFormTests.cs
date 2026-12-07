using System;
using System.Text.Json;
using TheConnectorApp.Services;
using Xunit;

namespace TheConnectorApp.Tests.Services;

public sealed class AssistantWebViewFormTests
{
    [Theory]
    [InlineData("https://attacker.example/search")]
    [InlineData("https://quickbase.com.attacker.example/search")]
    [InlineData("http://test.quickbase.com/search")]
    public void BuildQuickbaseSearchScript_UntrustedPageIsRejected(string currentUrl)
    {
        var script = AssistantWebViewForm.BuildQuickbaseSearchScript(
            "N12345",
            new Uri(currentUrl));

        Assert.Empty(script);
    }

    [Fact]
    public void BuildQuickbaseSearchScript_AllowedPageGuardsBeforeIdentifierPayload()
    {
        const string identifier = "N12345-script-payload-marker";

        var script = AssistantWebViewForm.BuildQuickbaseSearchScript(
            identifier,
            new Uri("https://test.quickbase.com/db/abc123"));

        Assert.NotEmpty(script);
        var guardIndex = script.IndexOf("location.protocol", StringComparison.Ordinal);
        var payloadIndex = script.IndexOf(JsonSerializer.Serialize(identifier), StringComparison.Ordinal);
        Assert.True(guardIndex >= 0);
        Assert.True(payloadIndex > guardIndex);
    }
}

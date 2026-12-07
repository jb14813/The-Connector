using Xunit;

namespace TheConnectorApp.Tests;

public class AssistantCredentialResolutionTests
{
    [Fact]
    public void ResolveAssistantCredentialPair_WithPartialInput_UsesStoredPair()
    {
        var resolved = Form1.ResolveAssistantCredentialPair(
            userText: "new-qb@example.com",
            passwordText: "",
            stored: ("stored-qb@example.com", "stored-pass"));

        Assert.Equal("stored-qb@example.com", resolved.User);
        Assert.Equal("stored-pass", resolved.Password);
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData("new-qb@example.com", "", false)]
    [InlineData("", "new-pass", false)]
    [InlineData("new-qb@example.com", "new-pass", false)]
    public void ShouldDeleteAssistantCredential_OnlyDeletesWhenBothFieldsAreBlank(
        string user,
        string password,
        bool expected)
    {
        Assert.Equal(expected, Form1.ShouldDeleteAssistantCredential(user, password));
    }
}

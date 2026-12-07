namespace TheConnectorApp.Services;

internal interface IAssistantManager : IDisposable
{
    bool QuickbaseButtonsEnabled { get; }
    bool AssetPandaButtonsEnabled { get; }
    bool HasQuickbaseCreds { get; }
    bool HasAssetCreds { get; }

    event Action? SessionStateChanged;

    void UpdateCredentials(string qbUser, string qbPass, string apUser, string apPass);
    Task InitializeAsync();
    Task EnsureSessionsAsync();
    Task OpenQuickbaseAsync(string tableKey, string tail);
    Task OpenAssetPandaAsync(string tail, bool assetItems = false);
    Task OpenFlightAwareAsync(string tail);
}

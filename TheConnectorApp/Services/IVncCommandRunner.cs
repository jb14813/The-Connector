namespace TheConnectorApp.Services;

internal interface IVncCommandRunner
{
    string? TabSlug { get; }
    Task<(bool Success, string Error, string Output)> RunCommandAsync(
        string command,
        string? input = null,
        CancellationToken ct = default);
}

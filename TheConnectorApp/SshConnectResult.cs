namespace TheConnectorApp;

/// <summary>
/// Result of an SSH connection attempt.
/// Invariants: Success => Error == null.
///             !Success => Error != null.
/// </summary>
internal sealed record SshConnectResult(bool Success, string? Error);

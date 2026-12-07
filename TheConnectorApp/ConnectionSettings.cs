namespace TheConnectorApp;

internal record ConnectionSettings(
    string? FtpLocalPath,
    string? CcsFtpLocalPath,
    bool FtpEnsureTailFolder,
    bool FtpCreateDailyFolders
);

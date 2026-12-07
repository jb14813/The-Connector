using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TheConnectorApp.Services;

internal enum UpdateCheckOutcome
{
    UpToDate,
    UpdateLaunched,
    NotConfigured,
    RemoteUnreachable,
    InstallerMissing,
    SignatureInvalid,
    SignerMismatch,
    LaunchFailed,
    UnknownError,
}

internal readonly record struct UpdateCheckResult(
    UpdateCheckOutcome Outcome,
    Version? LocalVersion = null,
    Version? RemoteVersion = null,
    string? Detail = null);

internal sealed class UpdateCheckerOptions
{
    public Func<string, bool> FileExists { get; init; } = File.Exists;

    public Func<string, Version?> ReadVersion { get; init; } = UpdateChecker.GetVersionSafe;

    public Func<string, string, ExecutableTrustStatus> EvaluateTrust { get; init; }
        = ExecutableTrustVerifier.EvaluateTrustedAppChildExecutable;

    public Action<string> LaunchProcess { get; init; } = DefaultLaunch;

    // Returns non-null: ProcessPath is nullable, ExecutablePath is not,
    // so the ?? expression narrows to string.
    public Func<string> CurrentExePath { get; init; } =
        () => Environment.ProcessPath ?? Application.ExecutablePath;

    // 2026-06-02: opens a deny-write/deny-delete lock on the installer, held by
    // RunCheckCore across the signature check AND the launch so the file can't be
    // swapped on its (network-share) source path in the TOCTOU window. Returns
    // null if it can't be opened — RunCheckCore then proceeds unlocked (no
    // regression vs. prior behavior). The installer is NOT copied/relocated; it
    // launches in place so the operator's update pathing is preserved.
    public Func<string, IDisposable?> OpenReadLock { get; init; } = DefaultOpenReadLock;

    private static void DefaultLaunch(string path)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            Arguments = "-update",
            UseShellExecute = true,
        })?.Dispose();
    }

    private static IDisposable? DefaultOpenReadLock(string path)
    {
        try
        {
            // FileShare.Read lets others read/execute the image (so the launch
            // can still open it) but denies write AND delete — so it cannot be
            // modified or swapped while we hold the handle.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class UpdateChecker
{
    private readonly UpdateCheckerOptions _options;

    public UpdateChecker()
        : this(new UpdateCheckerOptions()) { }

    internal UpdateChecker(UpdateCheckerOptions options)
    {
        _options = options;
    }

    public Task<UpdateCheckResult> CheckForUpdateNowAsync(
        string? installerPathOverride, CancellationToken ct = default)
    {
        // Single entry point for all checks; cadence/single-flight live in DailyUpdateScheduler (2026-06-09).
        // Task.Run carries ct here: if pre-canceled, await throws OCE and
        // the click handler catches it silently (§6 of the spec).
        return Task.Run(() => RunCheckCore(
            installerPathOverride,
            _options.CurrentExePath(),
            _options.FileExists,
            _options.ReadVersion,
            _options.EvaluateTrust,
            _options.LaunchProcess,
            _options.OpenReadLock,
            ct), ct);
    }

    internal static Version? GetVersionSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.ProductVersion ?? info.FileVersion;
            if (string.IsNullOrWhiteSpace(version)) return null;
            return Version.TryParse(version, out var parsed) ? parsed : null;
        }
        catch (Exception ex)
        {
            AssistantLogger.Error($"Failed to read version from {path}", ex);
            return null;
        }
    }

    internal static bool IsSameDirectory(string a, string b)
    {
        try
        {
            var fullA = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullB = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Directory comparison failed", ex);
            return false;
        }
    }

    internal static bool HasValidAuthenticodeSignature(string filePath)
    {
        try
        {
            // WinVerifyTrust with WINTRUST_ACTION_GENERIC_VERIFY_V2 checks the full
            // Authenticode chain: signature present, valid, and certificate trusted.
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePath,
            };

            var trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE (offline-safe)
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                dwStateAction = 0, // WTD_STATEACTION_IGNORE (one-shot verify, no close needed)
                dwProvFlags = 0x00000080, // WTD_CACHE_ONLY_URL_RETRIEVAL (don't call out to network)
            };

            var fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            try
            {
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
                trustData.pUnionData = fileInfoPtr;

                var actionId = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
                var result = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
                return result == 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(fileInfoPtr);
            }
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            AssistantLogger.Error($"Authenticode verification failed for {filePath}", ex);
            return false;
        }
    }

    #pragma warning disable SYSLIB0057 // X509Certificate.CreateFromSignedFile is obsolete — no replacement for signed-file cert extraction in .NET 9
    internal static bool TryGetSignerSubject(string filePath, out string subject)
    {
        subject = string.Empty;
        try
        {
            using var signedFileCertificate =
                System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(filePath);
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                signedFileCertificate);
            if (string.IsNullOrWhiteSpace(cert.Subject))
                return false;

            subject = cert.Subject;
            return true;
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
        {
            return false;
        }
    }

    #pragma warning restore SYSLIB0057

    internal static UpdateCheckResult RunCheckCore(
        string? installerPathOverride,
        string currentExePath,
        Func<string, bool> fileExists,
        Func<string, Version?> readVersion,
        Func<string, string, ExecutableTrustStatus> evaluateTrust,
        Action<string> launchProcess,
        Func<string, IDisposable?> openReadLock,
        CancellationToken ct)
    {
        try
        {
            // 1. Resolve remote root from installer path override.
            if (string.IsNullOrWhiteSpace(installerPathOverride))
                return new UpdateCheckResult(UpdateCheckOutcome.NotConfigured);

            var remoteRoot = Path.GetDirectoryName(installerPathOverride);
            if (string.IsNullOrWhiteSpace(remoteRoot))
                return new UpdateCheckResult(UpdateCheckOutcome.NotConfigured);

            // Reject self-update loop: remote root == current install dir.
            // Existing code (UpdateChecker.cs:43) compares against
            // AppPaths.BaseDirectory; deriving the comparison from
            // currentExePath instead keeps the check testable through
            // the same delegate seam and is functionally identical in
            // production (currentExePath's directory IS the base dir).
            var currentDir = Path.GetDirectoryName(currentExePath);
            if (!string.IsNullOrWhiteSpace(currentDir)
                && IsSameDirectory(remoteRoot, currentDir))
                return new UpdateCheckResult(UpdateCheckOutcome.NotConfigured);

            ct.ThrowIfCancellationRequested();

            // 2. Read remote payload version.
            var remotePayload = Path.Combine(remoteRoot, "TheConnector", "TheConnector.payload");
            if (!fileExists(remotePayload))
                return new UpdateCheckResult(UpdateCheckOutcome.RemoteUnreachable);

            var remoteVersion = readVersion(remotePayload);
            var localVersion = readVersion(currentExePath);
            if (remoteVersion is null || localVersion is null)
                return new UpdateCheckResult(UpdateCheckOutcome.RemoteUnreachable,
                    localVersion, remoteVersion);

            ct.ThrowIfCancellationRequested();

            // 3. Up-to-date check.
            if (remoteVersion <= localVersion)
                return new UpdateCheckResult(UpdateCheckOutcome.UpToDate,
                    localVersion, remoteVersion);

            // 4. The payload distribution requires its accompanying installer.
            var installerPath = Path.Combine(remoteRoot, "Installer.exe");
            if (!fileExists(installerPath))
                return new UpdateCheckResult(UpdateCheckOutcome.InstallerMissing,
                    localVersion, remoteVersion);

            ct.ThrowIfCancellationRequested();

            // 2026-06-02: hold a deny-write/deny-delete lock on the installer for
            // the entire verify+launch sequence so it can't be swapped on its
            // (network-share) source path between the signature check and the
            // launch (TOCTOU). The installer is NOT copied/relocated — it launches
            // in place so the operator's update pathing is preserved. A null guard
            // (open failed) degrades to the prior unlocked behavior. This is
            // layered with the installer's own post-copy payload signer check
            // (Installer.ps1) — neither alone is the whole story.
            using var installerGuard = openReadLock(installerPath);
            AssistantLogger.Info(installerGuard is not null
                ? $"Installer locked for verify+launch: {installerPath}"
                : $"Installer lock not acquired; proceeding unlocked: {installerPath}");

            // 5. Trust check — wrap to preserve transient-IO retry semantics
            //    (matches the existing UpdateChecker.cs:82-86 behavior).
            ExecutableTrustStatus trust;
            try
            {
                trust = evaluateTrust(currentExePath, installerPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AssistantLogger.Warn($"Transient IO during signature check: {ex.Message}");
                return new UpdateCheckResult(UpdateCheckOutcome.RemoteUnreachable,
                    localVersion, remoteVersion, ex.Message);
            }

            switch (trust)
            {
                case ExecutableTrustStatus.Trusted:
                    break; // proceed to launch
                case ExecutableTrustStatus.Missing:
                    return new UpdateCheckResult(UpdateCheckOutcome.InstallerMissing,
                        localVersion, remoteVersion);
                case ExecutableTrustStatus.ChildSignatureInvalid:
                    return new UpdateCheckResult(UpdateCheckOutcome.SignatureInvalid,
                        localVersion, remoteVersion);
                case ExecutableTrustStatus.SignerMismatch:
                case ExecutableTrustStatus.CurrentApplicationUnsigned:
                    return new UpdateCheckResult(UpdateCheckOutcome.SignerMismatch,
                        localVersion, remoteVersion);
                default:
                    return new UpdateCheckResult(UpdateCheckOutcome.UnknownError,
                        localVersion, remoteVersion);
            }

            ct.ThrowIfCancellationRequested();

            // 6. Launch.
            try
            {
                launchProcess(installerPath);
                return new UpdateCheckResult(UpdateCheckOutcome.UpdateLaunched,
                    localVersion, remoteVersion);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpdateCheckResult(UpdateCheckOutcome.LaunchFailed,
                    localVersion, remoteVersion, ex.Message);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AssistantLogger.Error("RunCheckCore unexpected failure", ex);
            return new UpdateCheckResult(UpdateCheckOutcome.UnknownError, Detail: ex.Message);
        }
    }

    // Outcomes after which DailyUpdateScheduler suppresses further startup/retry
    // checks for the rest of the process (its _startupBurned flag) — a definitive
    // "we showed the user something / the share is poisoned" result that repeat
    // settings-saves must not re-trigger. Distinct from IsDefinitiveOutcome (the
    // daily date-gate recording rule), which also records non-burning outcomes.
    internal static bool IsBurningOutcome(UpdateCheckOutcome outcome) => outcome switch
    {
        UpdateCheckOutcome.UpToDate => true,
        UpdateCheckOutcome.UpdateLaunched => true,
        UpdateCheckOutcome.SignatureInvalid => true,
        UpdateCheckOutcome.SignerMismatch => true,
        _ => false, // future members: default to NOT burning — opposite direction from IsDefinitiveOutcome on purpose (an unclassified outcome should stay retryable)
    };

    // 2026-06-09 spec §4.4: the daily date-gate's recording rule, total over the
    // enum. Distinct from IsBurningOutcome (the per-process startup-retry burn):
    // NotConfigured/InstallerMissing/LaunchFailed/UnknownError all RECORD the day
    // (they're persistent-for-today; not recording would re-probe on every
    // unlock), but only the four IsBurningOutcome members also burn the
    // startup/retry entry point.
    internal static bool IsDefinitiveOutcome(UpdateCheckOutcome outcome) => outcome switch
    {
        UpdateCheckOutcome.UpToDate => true,
        UpdateCheckOutcome.UpdateLaunched => true,
        UpdateCheckOutcome.NotConfigured => true,
        UpdateCheckOutcome.RemoteUnreachable => false,
        UpdateCheckOutcome.InstallerMissing => true,
        UpdateCheckOutcome.SignatureInvalid => true,
        UpdateCheckOutcome.SignerMismatch => true,
        UpdateCheckOutcome.LaunchFailed => true,
        UpdateCheckOutcome.UnknownError => true,
        _ => true, // future members: default to recording (fail toward not hammering); the policy test pins this fallback and should add explicit rows when the enum grows
    };

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid actionId, ref WinTrustData trustData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pUnionData;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}

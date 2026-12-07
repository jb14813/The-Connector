using System.ComponentModel;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TheConnectorApp.Services;

namespace TheConnectorApp;

internal static class CredentialStore
{
    private const string DefaultPrefix = "TheConnector";
    private static string _prefix = DefaultPrefix;
    private static readonly object RdpTrackingLock = new();

    internal static string? RdpTermsrvTargetsPathOverrideForTest { get; set; }
    private static string RdpTermsrvTargetsPath =>
        RdpTermsrvTargetsPathOverrideForTest ?? AppPaths.RdpTermsrvTargetsPath;

    internal static string TargetMain => $"{_prefix}/Main";
    internal static string TargetCcs => $"{_prefix}/Ccs";
    internal static string TargetRdp => $"{_prefix}/Rdp";
    internal static string TargetQuickbase => $"{_prefix}/Quickbase";
    internal static string TargetAssetPanda => $"{_prefix}/AssetPanda";
    internal static string TargetVnc => $"{_prefix}/Vnc";

    // 2026-09-09 (v7.10.0): the Copy companion's own logins. Separate targets
    // so a copy-station connection can never overwrite the aircraft Main/Rdp/Vnc
    // entries (spec section 8). CopyStation is the one login SSH and VNC share;
    // CopyRdp is the Organization (RDP) login.
    internal static string TargetCopyStation => $"{_prefix}/CopyStation";
    internal static string TargetCopyRdp => $"{_prefix}/CopyRdp";
    // 7.10.0 stored SSH and VNC separately. Their values carry over into
    // CopyStation, and these entries are removed once it is saved or cleared.
    internal static string LegacyTargetCopySsh => $"{_prefix}/CopySsh";
    internal static string LegacyTargetCopyVnc => $"{_prefix}/CopyVnc";

    /// <summary>
    /// Sets a custom prefix for credential targets. Used by tests to avoid
    /// overwriting real credentials. Returns an IDisposable that restores
    /// the default prefix on dispose.
    /// </summary>
    internal static IDisposable UsePrefix(string prefix)
    {
        var previous = _prefix;
        _prefix = prefix;
        return new PrefixScope(previous);
    }

    private sealed class PrefixScope(string previous) : IDisposable
    {
        public void Dispose() => _prefix = previous;
    }

    private record CredentialPayload(string Username, string Password);
    private record CredentialFile(
        CredentialPayload? Main,
        CredentialPayload? Ccs,
        CredentialPayload? Rdp,
        CredentialPayload? Quickbase,
        CredentialPayload? AssetPanda);

    public static void SaveMain(string username, string password)
        => WriteCredential(TargetMain, username, password);

    public static void SaveCcs(string username, string password)
        => WriteCredential(TargetCcs, username, password);

    public static void SaveRdp(string username, string password)
        => WriteCredential(TargetRdp, username, password);

    public static void SaveQuickbase(string username, string password)
        => WriteCredential(TargetQuickbase, username, password);

    public static void SaveAssetPanda(string username, string password)
        => WriteCredential(TargetAssetPanda, username, password);

    public static void SaveVnc(string password)
        => WriteCredential(TargetVnc, "vnc", password);

    // Drops the 7.10.0 SSH/VNC entries only after the write succeeds, so a
    // failed save never loses the values they hold.
    public static void SaveCopyStation(string username, string password)
    {
        WriteCredential(TargetCopyStation, username, password);
        DeleteLegacyCopyStationTargets();
    }

    public static void DeleteCopyStation()
    {
        DeleteCredential(TargetCopyStation);
        DeleteLegacyCopyStationTargets();
    }

    // Falls back to the 7.10.0 SSH entry, then the VNC one, so a login saved
    // before the merge keeps working until the page is next saved.
    public static (string Username, string Password)? LoadCopyStation()
        => ReadCredential(TargetCopyStation, requireBothHalves: false)
           ?? ReadCredential(LegacyTargetCopySsh, requireBothHalves: false)
           ?? ReadCredential(LegacyTargetCopyVnc, requireBothHalves: false);

    private static void DeleteLegacyCopyStationTargets()
    {
        DeleteCredential(LegacyTargetCopySsh);
        DeleteCredential(LegacyTargetCopyVnc);
    }

    public static void SaveCopyRdp(string username, string password)
        => WriteCredential(TargetCopyRdp, username, password);

    public static string? LoadVncPassword()
    {
        var cred = ReadCredential(TargetVnc);
        return cred?.Password;
    }

    public static void WriteRdpToCredentialManager(string host, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("Host is required for RDP credential.", nameof(host));
        }

        var bracketedHost = host.Contains(':') ? $"[{host}]" : host;
        var target = $"TERMSRV/{bracketedHost}";

        bool genericOk = TryWriteCredential(target, username, password, CredTypeGeneric, out var genericErr);
        bool domainOk = TryWriteCredential(target, username, password, CredTypeDomainPassword, out var domainErr);

        if (!genericOk && !domainOk)
        {
            // Surface the last error so the caller can display a meaningful failure.
            int code = domainErr != 0 ? domainErr : genericErr;
            throw new Win32Exception(code, "Could not write RDP credential to Windows Credential Manager.");
        }

        TrackRdpHost(host);
    }

    /// <summary>
    /// Removes TERMSRV/{host} credentials from Windows Credential Manager.
    /// Best-effort — silently ignores missing entries.
    /// </summary>
    public static void DeleteRdpFromCredentialManager(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        if (DeleteRdpCredentialTargets(host))
            ForgetRdpHost(host);
    }

    public static void CleanupTrackedRdpCredentials() =>
        CleanupTrackedRdpCredentials(DeleteRdpCredentialTargets);

    internal static void CleanupTrackedRdpCredentials(Func<string, bool> deleteCredentialTargets)
    {
        var failedHosts = new List<string>();
        foreach (var host in LoadTrackedRdpHosts())
        {
            if (!deleteCredentialTargets(host))
                failedHosts.Add(host);
        }

        lock (RdpTrackingLock)
        {
            SaveTrackedRdpHostsNoLock(failedHosts);
        }
    }

    private static bool DeleteRdpCredentialTargets(string host)
    {
        var bracketedHost = host.Contains(':') ? $"[{host}]" : host;
        var target = $"TERMSRV/{bracketedHost}";
        var genericDeleted = TryDeleteCredentialTarget(target, CredTypeGeneric);
        var domainDeleted = TryDeleteCredentialTarget(target, CredTypeDomainPassword);
        return genericDeleted && domainDeleted;
    }

    private static bool TryDeleteCredentialTarget(string target, uint type)
    {
        try
        {
            if (CredDelete(target, type, 0))
                return true;

            return Marshal.GetLastWin32Error() == 1168; // ERROR_NOT_FOUND
        }
        catch
        {
            return false;
        }
    }

    internal static IReadOnlyList<string> LoadTrackedRdpHosts()
    {
        lock (RdpTrackingLock)
        {
            return LoadTrackedRdpHostsNoLock();
        }
    }

    internal static void TrackRdpHost(string host)
    {
        var normalized = NormalizeRdpHostForTracking(host);
        if (normalized is null) return;

        lock (RdpTrackingLock)
        {
            var hosts = LoadTrackedRdpHostsNoLock();
            if (hosts.Any(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase)))
                return;

            hosts.Add(normalized);
            SaveTrackedRdpHostsNoLock(hosts);
        }
    }

    internal static void ForgetRdpHost(string host)
    {
        var normalized = NormalizeRdpHostForTracking(host);
        if (normalized is null) return;

        lock (RdpTrackingLock)
        {
            var hosts = LoadTrackedRdpHostsNoLock()
                .Where(x => !string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SaveTrackedRdpHostsNoLock(hosts);
        }
    }

    private static List<string> LoadTrackedRdpHostsNoLock()
    {
        try
        {
            var path = RdpTermsrvTargetsPath;
            if (!File.Exists(path)) return [];

            var raw = File.ReadAllText(path, Encoding.UTF8);
            var hosts = JsonSerializer.Deserialize<List<string>>(raw) ?? [];
            return NormalizeTrackedRdpHosts(hosts);
        }
        catch (Exception ex)
        {
            AssistantLogger.Warn($"Failed to read tracked RDP TERMSRV targets: {ex.Message}");
            return [];
        }
    }

    private static void SaveTrackedRdpHostsNoLock(IEnumerable<string> hosts)
    {
        try
        {
            var path = RdpTermsrvTargetsPath;
            var normalized = NormalizeTrackedRdpHosts(hosts);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            if (normalized.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            var tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(normalized), Encoding.UTF8);
            CurrentUserFileAcl.TryApplyToFile(tmpPath, "RDP TERMSRV tracking file");
            File.Move(tmpPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AssistantLogger.Warn($"Failed to update tracked RDP TERMSRV targets: {ex.Message}");
        }
    }

    private static string? NormalizeRdpHostForTracking(string host)
    {
        var normalized = host.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static List<string> NormalizeTrackedRdpHosts(IEnumerable<string?> hosts)
    {
        var normalized = new List<string>();
        foreach (var host in hosts)
        {
            if (string.IsNullOrWhiteSpace(host)) continue;
            var trimmed = host.Trim();
            if (normalized.Any(x => string.Equals(x, trimmed, StringComparison.OrdinalIgnoreCase)))
                continue;
            normalized.Add(trimmed);
        }
        return normalized;
    }

    private static bool TryWriteCredential(string target, string username, string password, uint type, out int error)
    {
        IntPtr blobPtr = IntPtr.Zero;
        try
        {
            blobPtr = Marshal.StringToCoTaskMemUni(password);
            var credential = new NativeCredential
            {
                Type = type,
                TargetName = target,
                UserName = username,
                CredentialBlob = blobPtr,
                CredentialBlobSize = (uint)(password.Length * sizeof(char)),
                Persist = CredPersistEnterprise,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                Comment = string.Empty,
                TargetAlias = string.Empty
            };

            if (CredWrite(ref credential, 0))
            {
                error = 0;
                return true;
            }

            error = Marshal.GetLastWin32Error();
            return false;
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                Marshal.ZeroFreeCoTaskMemUnicode(blobPtr);
            }
        }
    }

    public static (string Username, string Password)? LoadMain()
        => ReadCredential(TargetMain);

    public static (string Username, string Password)? LoadCcs()
        => ReadCredential(TargetCcs);

    public static (string Username, string Password)? LoadRdp()
        => ReadCredential(TargetRdp);

    public static (string Username, string Password)? LoadQuickbase()
        => ReadCredential(TargetQuickbase);

    public static (string Username, string Password)? LoadAssetPanda()
        => ReadCredential(TargetAssetPanda);

    public static (string Username, string Password)? LoadCopyRdp()
        => ReadCredential(TargetCopyRdp, requireBothHalves: false);

    /// <summary>
    /// One-time migration: reads credentials.json (DPAPI-encrypted), writes each
    /// credential to Windows Credential Manager, then deletes the file.
    /// No-op if the file does not exist.
    /// </summary>
    public static void MigrateFromFile() =>
        MigrateFromFile(AppPaths.CredentialStorePath, AppPaths.LegacyCredentialStorePath);

    internal static void MigrateFromFile(string path, string legacyPath)
    {
        try
        {
            string? filePath = File.Exists(path) ? path
                : File.Exists(legacyPath) ? legacyPath
                : null;

            if (filePath is null)
                return;

            var raw = File.ReadAllText(filePath, Encoding.UTF8);
            var bundle = JsonSerializer.Deserialize<CredentialFile>(raw);
            if (bundle is null)
                return;

            int migrated = 0, failed = 0;
            void TryMigrate(CredentialPayload? payload, string target)
            {
                try { if (MigrateEntry(payload, target)) migrated++; }
                catch (Exception ex) { failed++; AssistantLogger.Error($"Failed to migrate credential '{target}'", ex); }
            }

            TryMigrate(bundle.Main, TargetMain);
            TryMigrate(bundle.Ccs, TargetCcs);
            TryMigrate(bundle.Rdp, TargetRdp);
            TryMigrate(bundle.Quickbase, TargetQuickbase);
            TryMigrate(bundle.AssetPanda, TargetAssetPanda);

            if (failed == 0)
            {
                TryDeleteFile(path);
                TryDeleteFile(legacyPath);
            }

            AssistantLogger.Info($"Migrated {migrated} credentials from JSON file to Windows Credential Manager{(failed > 0 ? $" ({failed} failed — file preserved)" : "")}.");
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("Failed to migrate credentials from file", ex);
        }
    }

    /// <summary>Returns true if a credential was actually written.</summary>
    private static bool MigrateEntry(CredentialPayload? payload, string target)
    {
        if (payload is null) return false;
        if (string.IsNullOrWhiteSpace(payload.Username) || string.IsNullOrWhiteSpace(payload.Password))
            throw new InvalidDataException("Legacy credential payload is incomplete.");

        var password = Unprotect(payload.Password);
        if (string.IsNullOrEmpty(password))
            throw new CryptographicException("Legacy credential password could not be decrypted.");

        WriteCredential(target, payload.Username, password);
        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            AssistantLogger.Error($"Could not delete legacy credential file: {path}", ex);
        }
    }

    internal static string Protect(string plainText)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    internal static string Unprotect(string protectedText)
    {
        try
        {
            var bytes = Convert.FromBase64String(protectedText);
            var unprotected = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(unprotected);
            }
            finally
            {
                Array.Clear(unprotected, 0, unprotected.Length);
            }
        }
        catch (Exception ex)
        {
            AssistantLogger.Error("DPAPI credential decryption failed", ex);
            return string.Empty;
        }
    }

    private static void WriteCredential(string target, string username, string password)
    {
        IntPtr blobPtr = IntPtr.Zero;
        try
        {
            blobPtr = Marshal.StringToCoTaskMemUni(password);
            var cred = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = username,
                CredentialBlob = blobPtr,
                CredentialBlobSize = (uint)(password.Length * sizeof(char)),
                Persist = CredPersistEnterprise,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                Comment = string.Empty,
                TargetAlias = string.Empty
            };

            if (!CredWrite(ref cred, 0))
            {
                int err = Marshal.GetLastWin32Error();
                throw new System.ComponentModel.Win32Exception(err,
                    $"CredWrite failed for target '{target}'.");
            }
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
                Marshal.ZeroFreeCoTaskMemUnicode(blobPtr);
        }
    }

    // 2026-09-09 (v7.10.0): requireBothHalves keeps the aircraft contract (a
    // half-filled entry reads as "not configured"). The Copy-Stations page opts
    // out because an RDP username with no password is a valid prefill-only
    // configuration (spec section 8).
    private static (string Username, string Password)? ReadCredential(
        string target,
        bool requireBothHalves = true)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out IntPtr credPtr))
            return null;

        var native = new NativeCredential();
        try
        {
            native = Marshal.PtrToStructure<NativeCredential>(credPtr);
            var username = native.UserName;
            var password = native.CredentialBlobSize > 0 && native.CredentialBlob != IntPtr.Zero
                ? Marshal.PtrToStringUni(native.CredentialBlob,
                    (int)(native.CredentialBlobSize / sizeof(char)))
                : null;

            if (requireBothHalves && (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)))
                return null;

            // A stored entry always has at least one half; both blank means the
            // caller deleted it, and CredRead above already returned false.
            if (string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(password))
                return null;

            return (username ?? string.Empty, password ?? string.Empty);
        }
        finally
        {
            // Zero the password blob before freeing so it does not linger in the heap.
            if (native.CredentialBlobSize > 0 && native.CredentialBlob != IntPtr.Zero)
            {
                for (int i = 0; i < (int)native.CredentialBlobSize; i++)
                    Marshal.WriteByte(native.CredentialBlob, i, 0);
            }
            CredFree(credPtr);
        }
    }

    internal static void DeleteCredential(string target)
    {
        if (!CredDelete(target, CredTypeGeneric, 0))
        {
            var err = Marshal.GetLastWin32Error();
            // ERROR_NOT_FOUND (1168) is expected when the credential doesn't exist
            if (err != 1168)
                AssistantLogger.Warn($"CredDelete failed for '{target}': Win32 error {err}");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredWriteW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite([In] ref NativeCredential userCredential, [In] uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredReadW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredDeleteW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint reservedFlag);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr cred);

    private const uint CredTypeGeneric = 1;
    private const uint CredTypeDomainPassword = 2;
    private const uint CredPersistEnterprise = 3;
}

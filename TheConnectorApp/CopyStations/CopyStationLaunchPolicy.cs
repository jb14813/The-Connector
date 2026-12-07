namespace TheConnectorApp.CopyStations;

// The four values from the Copy-Stations settings page. The Copy Station login
// serves both SSH and VNC (it is the same account on every copy station); the
// Organization login is the RDP sign-in. Any of them may be null or blank; the
// policy below decides what a blank means for each protocol.
internal readonly record struct CopyStationCredentials(
    string? StationUser,
    string? StationPassword,
    // The Organization login, used only for RDP.
    string? RdpUser,
    string? RdpPassword);

// Everything StartRdpFlow needs for a Copy tab's RDP launch.
internal readonly record struct RdpLaunchPlan(
    // Embedded as username:s: in the .rdp file when non-empty; prefills the
    // Windows prompt even in prompt mode.
    string Username,
    // Only non-empty when BOTH halves were supplied; a lone password is dropped.
    string Password,
    // False only when both halves were supplied.
    bool PromptForCredentials,
    // True only when both halves were supplied: never a username-less TERMSRV entry.
    bool PersistTermsrvCredential,
    // ALWAYS false for Copy: a copy-station connection must never overwrite the
    // aircraft RDP credential (spec section 7.2).
    bool PersistAircraftRdpCredentials,
    // Always false for Copy: copy stations map no drives (spec section 3, goal 4).
    bool MapAllDrives,
    // Always empty for Copy: no SUBST folders either.
    IReadOnlyList<string> ExtraFolders);

// Pure routing rules for a Copy tab. No WinForms, no I/O — every branch in
// spec sections 5.3 and 7.2 is a unit test in CopyStationLaunchPolicyTests.
internal static class CopyStationLaunchPolicy
{
    public static RdpLaunchPlan PlanRdp(CopyStationCredentials credentials)
    {
        var user = Trim(credentials.RdpUser);
        var password = credentials.RdpPassword ?? string.Empty;
        // A username without @example.com counts as blank: the page refuses to
        // save one, and one typed but not saved must not reach mstsc either.
        bool hasUser = OrganizationLogin.IsValidUsername(user);
        // Whitespace-only is blank: a password made of spaces is not a credential.
        bool hasPassword = !string.IsNullOrWhiteSpace(password);
        bool complete = hasUser && hasPassword;

        return new RdpLaunchPlan(
            Username: hasUser ? user : string.Empty,
            // Drop a lone password: mstsc would otherwise be handed half a credential.
            Password: complete ? password : string.Empty,
            PromptForCredentials: !complete,
            PersistTermsrvCredential: complete,
            PersistAircraftRdpCredentials: false,
            MapAllDrives: false,
            ExtraFolders: Array.Empty<string>());
    }

    // Null means "not configured": the caller shows the Copy-Stations message
    // and does not connect.
    public static (string User, string Password)? SshCredentials(CopyStationCredentials credentials)
    {
        var user = Trim(credentials.StationUser);
        var password = credentials.StationPassword ?? string.Empty;
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        return (user, password);
    }

    // Null means "no Copy Station password configured". VNC reuses the Copy
    // Station login; the username is optional there and is returned as null
    // when blank so the caller omits the .vnc username line.
    public static (string? User, string Password)? VncCredentials(CopyStationCredentials credentials)
    {
        var password = credentials.StationPassword ?? string.Empty;
        if (string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        var user = Trim(credentials.StationUser);
        return (string.IsNullOrWhiteSpace(user) ? null : user, password);
    }

    private static string Trim(string? value) => (value ?? string.Empty).Trim();
}

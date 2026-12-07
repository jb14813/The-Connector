namespace TheConnectorApp.CopyStations;

// The copy stations' RDP sign-in is the user's Organization account, always
// name@example.com. One rule shared by the Copy-Stations page (which refuses
// to save any other name) and the RDP launch plan (which ignores one).
internal static class OrganizationLogin
{
    // Also the grey hint text in the empty Organization Username box.
    public const string Domain = "@example.com";

    // Blank is not a username; the domain is accepted in any letter case.
    public static bool IsValidUsername(string? value)
    {
        var username = (value ?? string.Empty).Trim();
        // Longer than the domain alone: "@example.com" by itself has no name.
        return username.Length > Domain.Length
            && username.EndsWith(Domain, StringComparison.OrdinalIgnoreCase);
    }
}

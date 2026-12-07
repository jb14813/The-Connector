using System.Security.AccessControl;
using System.Security.Principal;

namespace TheConnectorApp.Services;

internal static class CurrentUserFileAcl
{
    public static void TryApplyToFile(string path, string description)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            if (userSid is null)
                return;

            var security = BuildFileSecurity(userSid);
            FileSystemAclExtensions.SetAccessControl(new FileInfo(path), security);
        }
        catch (Exception ex) when (
            ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or IdentityNotMappedException
            or PrivilegeNotHeldException
            or ArgumentException
            or PlatformNotSupportedException)
        {
            AssistantLogger.Warn($"Could not apply current-user ACL to {description}: {ex.Message}");
        }
    }

    internal static FileSecurity BuildFileSecurity(SecurityIdentifier currentUserSid)
    {
        var security = new FileSecurity();
        security.SetOwner(currentUserSid);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControl(security, currentUserSid);
        AddFullControl(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        AddFullControl(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        return security;
    }

    private static void AddFullControl(FileSecurity security, IdentityReference identity)
    {
        security.AddAccessRule(new FileSystemAccessRule(
            identity,
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
    }
}

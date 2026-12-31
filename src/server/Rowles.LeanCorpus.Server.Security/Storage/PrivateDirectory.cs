using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>Creates directories that only the server's own account may read.</summary>
internal static class PrivateDirectory
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates <paramref name="path"/> and any missing parents up to <paramref name="systemRoot"/>, and tightens both
    /// if they already exist with wider permissions. On Unix only the server's account has access (0700). On Windows
    /// the server's account, the system account and administrators do, and nothing is inherited from the data root.
    /// </summary>
    internal static DirectoryInfo Ensure(string path, string? systemRoot = null)
    {
        if (systemRoot is not null)
            Tighten(Create(systemRoot));
        DirectoryInfo directory = Create(path);
        Tighten(directory);
        return directory;
    }

    private static DirectoryInfo Create(string path) =>
        OperatingSystem.IsWindows() ? Directory.CreateDirectory(path) : Directory.CreateDirectory(path, OwnerOnly);

    private static void Tighten(DirectoryInfo directory)
    {
        if (OperatingSystem.IsWindows())
            TightenAccessRules(directory);
        else if ((directory.UnixFileMode & ~OwnerOnly) != 0)
            directory.UnixFileMode = OwnerOnly;
    }

    [SupportedOSPlatform("windows")]
    private static void TightenAccessRules(DirectoryInfo directory)
    {
        using WindowsIdentity server = WindowsIdentity.GetCurrent();
        HashSet<IdentityReference> allowed =
        [
            server.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        ];
        DirectorySecurity current = directory.GetAccessControl(AccessControlSections.Access);
        IdentityReference[] present = [.. current.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(static rule => rule.IdentityReference)];
        if (current.AreAccessRulesProtected && allowed.SetEquals(present))
            return;

        DirectorySecurity tightened = new();
        tightened.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (IdentityReference account in allowed)
        {
            tightened.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        directory.SetAccessControl(tightened);
    }
}

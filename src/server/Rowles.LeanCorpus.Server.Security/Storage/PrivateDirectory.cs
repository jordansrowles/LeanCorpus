namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>Creates directories that only the server's own account may read.</summary>
internal static class PrivateDirectory
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates <paramref name="path"/> and any missing parents up to <paramref name="systemRoot"/> as owner-only
    /// (0700) on Unix, and tightens <paramref name="systemRoot"/> and <paramref name="path"/> if they already exist
    /// with wider permissions. Windows inherits the data root's ACLs.
    /// </summary>
    internal static DirectoryInfo Ensure(string path, string? systemRoot = null)
    {
        if (OperatingSystem.IsWindows())
            return Directory.CreateDirectory(path);

        if (systemRoot is not null)
            Tighten(Directory.CreateDirectory(systemRoot, OwnerOnly));
        DirectoryInfo directory = Directory.CreateDirectory(path, OwnerOnly);
        Tighten(directory);
        return directory;
    }

    private static void Tighten(DirectoryInfo directory)
    {
        if (!OperatingSystem.IsWindows() && (directory.UnixFileMode & ~OwnerOnly) != 0)
            directory.UnixFileMode = OwnerOnly;
    }
}

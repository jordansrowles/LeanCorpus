namespace Rowles.LeanCorpus.DependencyInjection.Internal;

/// <summary>
/// Compares index directory paths the way the operating system usually does. On a macOS volume that tells upper from
/// lower case, two directories whose names differ only in that count as one.
/// </summary>
internal static class LeanCorpusIndexPaths
{
    /// <summary>Gets the comparer: case-insensitive on Windows and macOS, case-sensitive elsewhere.</summary>
    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Returns the full path without a trailing separator.</summary>
    internal static string Canonicalise(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>Follows the symbolic links in a full path, so that every way to one directory gives one name.</summary>
    internal static string ResolveLinks(string fullPath) => ResolveLinks(fullPath, depth: 0);

    private static string ResolveLinks(string fullPath, int depth)
    {
        // The operating system refuses chains of links that are this long.
        if (depth > 40)
            return fullPath;

        string current = Path.GetPathRoot(fullPath) ?? string.Empty;
        foreach (string part in fullPath[current.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                if (new DirectoryInfo(current) is { LinkTarget: not null } link && link.ResolveLinkTarget(returnFinalTarget: false) is { } target)
                    current = ResolveLinks(Canonicalise(target.FullName), depth + 1);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // What cannot be read keeps the name it was given. Opening the index reports the real problem.
            }
        }

        return current;
    }
}

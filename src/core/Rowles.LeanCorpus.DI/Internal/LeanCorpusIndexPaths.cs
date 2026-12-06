namespace Rowles.LeanCorpus.DependencyInjection.Internal;

/// <summary>Compares index directory paths the way the operating system usually does.</summary>
internal static class LeanCorpusIndexPaths
{
    /// <summary>Gets the comparer: case-insensitive on Windows and macOS, case-sensitive elsewhere.</summary>
    internal static StringComparer Comparer { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Returns the full path without a trailing separator.</summary>
    internal static string Canonicalise(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Fixtures;

/// <summary>
/// Confines destructive chaos effects to owned subdirectories of the ADR046 chaos area.
/// </summary>
internal static class ChaosRoots
{
    /// <summary>
    /// Returns the canonical path of an owned chaos directory. The chaos area itself, anything
    /// outside it and any path that traverses a link or reparse point are refused.
    /// </summary>
    internal static string RequireOwned(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string area = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RepositoryTemporaryStorage.GetAreaRoot("chaos")));
        string relative = Path.GetRelativePath(area, full);
        if (relative is "." or ".." || Path.IsPathRooted(relative) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Use an owned chaos subdirectory.", nameof(root));
        string current = area;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A chaos root cannot traverse a link.");
        }
        return full;
    }

    /// <summary>Copies the regular top-level files of an owned directory into a new owned directory.</summary>
    internal static string CopyFlat(string source, string destination)
    {
        source = RequireOwned(source);
        Directory.CreateDirectory(destination);
        destination = RequireOwned(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            if (new FileInfo(file).LinkTarget is not null)
                throw new IOException("Cannot copy a linked chaos fixture.");
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        return destination;
    }
}

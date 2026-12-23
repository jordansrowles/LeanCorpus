namespace Rowles.LeanCorpus.Index;

/// <summary>When a searcher checks the contents of index files against their checksums.</summary>
public enum FileCheckMode
{
    /// <summary>
    /// Opening checks the structure of every file and the contents of small ones. A background thread
    /// checks the rest, reading each file once. Not supported in browser WebAssembly.
    /// </summary>
    Background,

    /// <summary>Opening checks the contents of every file before the first search, and falls back to an older commit when one is damaged.</summary>
    OnOpen,

    /// <summary>Opening checks the structure of every file and the contents of small ones. The rest are never checked.</summary>
    Off
}

/// <summary>What a searcher does when the background check finds a damaged file.</summary>
public enum DamagedFilePolicy
{
    /// <summary>Report the damage and keep searching.</summary>
    Report,

    /// <summary>Report the damage and make every later read of that segment fail.</summary>
    FailSearches
}

/// <summary>An index file whose contents do not match its checksum.</summary>
/// <param name="DirectoryPath">The index directory.</param>
/// <param name="SegmentId">The segment the file belongs to.</param>
/// <param name="FileName">The damaged file.</param>
/// <param name="Reason">What was wrong with it.</param>
public sealed record DamagedFile(string DirectoryPath, string SegmentId, string FileName, string Reason);

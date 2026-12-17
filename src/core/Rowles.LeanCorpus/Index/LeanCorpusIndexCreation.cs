namespace Rowles.LeanCorpus.Index;

/// <summary>Whether opening a <see cref="LeanCorpusIndexHandle"/> may create a new index.</summary>
public enum LeanCorpusIndexCreation
{
    /// <summary>The directory must already contain a committed index.</summary>
    OpenExisting,

    /// <summary>The directory must not contain a committed index. The handle creates one with an initial empty commit.</summary>
    CreateNew,

    /// <summary>Opens a committed index, or creates one when the directory has no commit.</summary>
    OpenOrCreate,

    /// <summary>
    /// The directory must already exist. A directory without a commit opens as an empty index and opening writes
    /// nothing; a writer writes the first commit when it commits. Use this for a copy that receives its first commit
    /// later, such as a read-only replica.
    /// </summary>
    OpenDirectory,
}

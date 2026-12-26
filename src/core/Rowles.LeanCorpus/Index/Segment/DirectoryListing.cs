using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// The names of a folder's files, read once on first use. For checking the segments of one commit: all their files are
/// there before the commit is, and reading the folder again for each segment takes long when there are many.
/// </summary>
internal sealed class DirectoryListing(MMapDirectory directory)
{
    private string[]? _names;

    /// <summary>Returns the names that start with <paramref name="prefix"/>, in ordinal order.</summary>
    internal IEnumerable<string> StartingWith(string prefix)
    {
        if (_names is null)
        {
            string[] names = directory.ListAll();
            Array.Sort(names, StringComparer.Ordinal);
            _names = names;
        }

        // No name is equal to a segment's ID, but one that is belongs to the result as well.
        int index = Array.BinarySearch(_names, prefix, StringComparer.Ordinal);
        for (int i = index < 0 ? ~index : index; i < _names.Length && _names[i].StartsWith(prefix, StringComparison.Ordinal); i++)
            yield return _names[i];
    }
}

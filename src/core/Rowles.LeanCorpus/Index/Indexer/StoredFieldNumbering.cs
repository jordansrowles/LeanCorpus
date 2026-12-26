namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// The names of a writer's stored fields, in the order in which its segments number them. A merge can copy the compressed
/// blocks of a segment only while its fields have the same numbers as those of the segments before it. Without this, a
/// field that some documents lack would get another number in each segment.
/// </summary>
internal sealed class StoredFieldNumbering
{
    /// <summary>Later names are numbered by each segment for itself, as every segment stores the names before them.</summary>
    internal const int MaxNames = 256;

    private readonly Lock _lock = new();
    private string[] _names = [];

    /// <summary>The names so far. The array never changes.</summary>
    internal string[] Names => Volatile.Read(ref _names);

    internal void Add(string name)
    {
        lock (_lock)
        {
            if (_names.Length < MaxNames && !_names.Contains(name, StringComparer.Ordinal))
                Volatile.Write(ref _names, [.. _names, name]);
        }
    }
}

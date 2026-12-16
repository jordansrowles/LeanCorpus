namespace Rowles.LeanCorpus.Store;

/// <summary>Shares the browser runtime's private copy of a leased immutable compound range.</summary>
internal sealed class BrowserCompoundMapping
{
    private static readonly Dictionary<(string Path, long Offset, long Length), BrowserCompoundMapping> s_ranges = [];
    private readonly (string Path, long Offset, long Length) _range;
    private int _readers;

    private BrowserCompoundMapping((string Path, long Offset, long Length) range)
    {
        _range = range;
        Owner = new IndexInput(range.Path, range.Offset, range.Length);
    }

    internal IndexInput Owner { get; }

    internal static BrowserCompoundMapping Acquire(string path, long offset, long length)
    {
        var key = (Path.GetFullPath(path), offset, length);
        lock (s_ranges)
        {
            if (!s_ranges.TryGetValue(key, out var mapping))
            {
                mapping = new BrowserCompoundMapping(key);
                s_ranges.Add(key, mapping);
            }
            mapping._readers++;
            return mapping;
        }
    }

    internal void Release()
    {
        lock (s_ranges)
        {
            if (_readers == 1)
            {
                // Cleanup can release the pointer before failing. A retry must
                // leave any replacement acquired for the same range intact.
                if (s_ranges.TryGetValue(_range, out var current) && ReferenceEquals(current, this))
                    s_ranges.Remove(_range);
                Owner.Dispose();
            }
            _readers--;
        }
    }
}

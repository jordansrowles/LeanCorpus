namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// In-memory admission state for segments that queued deletes must not treat as wholly older
/// (ADR061). A segment without an entry holds only documents admitted before every queued delete.
/// </summary>
/// <remarks>
/// Entries exist only while deletes are pending. Applying the whole queue after every buffered
/// document has been published leaves no delete older than any segment document, so the
/// writer then clears every entry.
/// </remarks>
internal sealed class SegmentDeleteFilters
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Filter> _filters = new(StringComparer.Ordinal);

    /// <summary>
    /// Admission state of one segment.
    /// </summary>
    /// <param name="DocSequences">
    /// Admission number of each document by segment document ID, or <see langword="null"/>
    /// when every document predates every delete numbered above <paramref name="ResolvedThrough"/>.
    /// </param>
    /// <param name="ResolvedThrough">
    /// Deletes numbered at or below this value must not be applied to the segment. Set for a
    /// segment imported by <c>AddIndexes</c>, whose documents are admitted at import.
    /// </param>
    internal readonly record struct Filter(long[]? DocSequences, long ResolvedThrough)
    {
        /// <summary>Whether the delete numbered <paramref name="sequence"/> can affect this segment.</summary>
        internal bool Admits(long sequence) => sequence > ResolvedThrough;

        /// <summary>Whether the delete numbered <paramref name="sequence"/> applies to the document.</summary>
        internal bool Applies(long sequence, int docId)
            => DocSequences is null || (uint)docId >= (uint)DocSequences.Length || DocSequences[docId] < sequence;
    }

    /// <summary>Number of segments with retained admission state.</summary>
    internal int Count
    {
        get { lock (_gate) return _filters.Count; }
    }

    /// <summary>Retains per-document admission numbers for a newly published segment.</summary>
    internal void Retain(string segmentId, long[] docSequences)
    {
        lock (_gate)
            _filters[segmentId] = new Filter(docSequences, 0);
    }

    /// <summary>
    /// Records that deletes numbered at or below <paramref name="resolvedThrough"/> do not apply
    /// to any document of the segment.
    /// </summary>
    internal void MarkResolved(string segmentId, long resolvedThrough)
    {
        lock (_gate)
            _filters[segmentId] = new Filter(null, resolvedThrough);
    }

    /// <summary>Returns the segment's filter, or <see langword="null"/> when it has none.</summary>
    internal Filter? Get(string segmentId)
    {
        lock (_gate)
            return _filters.TryGetValue(segmentId, out var filter) ? filter : null;
    }

    /// <summary>Releases one segment's entry when the segment leaves the segment set.</summary>
    internal void Remove(string segmentId)
    {
        lock (_gate)
            _filters.Remove(segmentId);
    }

    /// <summary>Releases every entry once no queued delete remains.</summary>
    internal void Clear()
    {
        lock (_gate)
            _filters.Clear();
    }
}

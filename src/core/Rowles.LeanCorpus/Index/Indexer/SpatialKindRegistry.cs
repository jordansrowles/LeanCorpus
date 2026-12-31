using System.Numerics;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// The spatial kinds each field of the index holds, so that a document with another kind is refused before anything
/// changes (ADR034). A field that already holds several kinds, as LeanCorpus 4.x allowed, accepts those and no other.
/// </summary>
/// <remarks>
/// What is recorded can be more than the index still holds, because deleting documents does not change it. Before it
/// refuses a kind, or accepts one of several, the writer therefore reviews the field once after each full flush or
/// applied delete.
/// </remarks>
internal sealed class SpatialKindRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _fields = new(StringComparer.Ordinal);
    private int _epoch = 1;
    private bool _flushing;

    private struct Entry
    {
        /// <summary>Kinds of the writer's segments.</summary>
        public byte Segments;
        /// <summary>Kinds of documents admitted since the last full flush began.</summary>
        public byte Buffered;
        /// <summary>Kinds of documents admitted before the full flush that is running.</summary>
        public byte Flushing;
        /// <summary>The epoch <see cref="Segments"/> was last compared with the segments' documents.</summary>
        public int Reviewed;

        public readonly byte All => (byte)(Segments | Buffered | Flushing);
    }

    private static byte Bit(SpatialFieldKind kind) => (byte)(1 << (int)kind);

    #region Segments

    /// <summary>Records what a segment holds when it becomes one of the writer's.</summary>
    internal void AddSegment(SegmentInfo segment)
    {
        if (segment.HasNothingToKeep)
            return;
        lock (_lock)
        {
            foreach (SpatialFieldInfo field in segment.SpatialFields)
                AddToSegments(field.FieldName, field.Kind);
            // Older segments record only the two coordinate fields of a Geo point.
            foreach (string name in segment.FieldNames)
            {
                if (name.EndsWith("_lat", StringComparison.Ordinal)
                    && SpatialPointFieldCompatibility.TryGetKind(segment, name[..^4], out SpatialFieldKind kind))
                    AddToSegments(name[..^4], kind);
            }
        }
    }

    private void AddToSegments(string field, SpatialFieldKind kind)
    {
        Entry entry = _fields.GetValueOrDefault(field);
        entry.Segments |= Bit(kind);
        _fields[field] = entry;
    }

    /// <summary>Notes that documents may have gone, so what is recorded may be more than is left.</summary>
    internal void DocumentsChanged()
    {
        lock (_lock)
            _epoch++;
    }

    /// <summary>
    /// Begins a flush of every buffer. Documents are admitted inside their buffer, so those recorded until now are in a
    /// segment once every buffer has been flushed.
    /// </summary>
    internal void BeginFullFlush()
    {
        lock (_lock)
        {
            _flushing = true;
            foreach (string field in _fields.Keys.ToArray())
            {
                Entry entry = _fields[field];
                entry.Flushing |= entry.Buffered;
                entry.Buffered = 0;
                _fields[field] = entry;
            }
        }
    }

    /// <summary>Ends a full flush after its segments were added. Documents that failed leave nothing behind.</summary>
    internal void EndFullFlush()
    {
        lock (_lock)
        {
            if (!_flushing)
                return;
            _flushing = false;
            _epoch++;
            foreach (string field in _fields.Keys.ToArray())
            {
                Entry entry = _fields[field];
                entry.Flushing = 0;
                _fields[field] = entry;
            }
        }
    }

    #endregion

    #region Admission

    /// <summary>
    /// Accepts or refuses a kind. Returns false when the segments' documents have to be looked at first: the kind would be
    /// refused, or the field holds several, and documents may have gone since the last look.
    /// </summary>
    internal bool TryAccept(string field, SpatialFieldKind kind)
    {
        lock (_lock)
        {
            if (!_fields.TryGetValue(field, out Entry entry) || entry.All == Bit(kind))
                return true;
            if (entry.Segments != 0 && entry.Reviewed != _epoch)
                return false;
            Ensure(field, kind);
            return true;
        }
    }

    /// <summary>Replaces the kinds of a field's segments with those their documents still use.</summary>
    internal void Review(string field, Func<SpatialFieldKind, bool> isUsed)
    {
        byte recorded;
        lock (_lock)
            recorded = _fields.GetValueOrDefault(field).Segments;
        byte used = 0;
        foreach (SpatialFieldKind kind in Enum.GetValues<SpatialFieldKind>())
        {
            if ((recorded & Bit(kind)) != 0 && isUsed(kind))
                used |= Bit(kind);
        }
        lock (_lock)
        {
            Entry entry = _fields.GetValueOrDefault(field);
            entry.Segments = used;
            entry.Reviewed = _epoch;
            _fields[field] = entry;
        }
    }

    /// <summary>Refuses a kind the field does not hold, when it holds another.</summary>
    internal void EnsureAccepted(string field, SpatialFieldKind kind)
    {
        lock (_lock)
            Ensure(field, kind);
    }

    /// <summary>Refuses the document or block when any of its fields would change kind, and otherwise records them all.</summary>
    internal void Reserve(IReadOnlyList<(string Field, SpatialFieldKind Kind)> fields)
    {
        lock (_lock)
        {
            foreach ((string field, SpatialFieldKind kind) in fields)
                Ensure(field, kind);
            for (int i = 1; i < fields.Count; i++)
            {
                (string field, SpatialFieldKind kind) = fields[i];
                for (int j = 0; j < i; j++)
                {
                    if (fields[j].Kind != kind && string.Equals(fields[j].Field, field, StringComparison.Ordinal)
                        && _fields.GetValueOrDefault(field).All == 0)
                        throw Conflict(field, kind, Bit(fields[j].Kind));
                }
            }
            foreach ((string field, SpatialFieldKind kind) in fields)
            {
                Entry entry = _fields.GetValueOrDefault(field);
                entry.Buffered |= Bit(kind);
                _fields[field] = entry;
            }
        }
    }

    private void Ensure(string field, SpatialFieldKind kind)
    {
        byte held = _fields.GetValueOrDefault(field).All;
        if (held != 0 && (held & Bit(kind)) == 0)
            throw Conflict(field, kind, held);
    }

    #endregion

    private static InvalidOperationException Conflict(string field, SpatialFieldKind kind, byte held)
    {
        string kinds = string.Join(" and ", Enum.GetValues<SpatialFieldKind>().Where(value => (held & Bit(value)) != 0));
        return new InvalidOperationException(
            $"Spatial field '{field}' holds {kinds} values, so a document with a {kind} value in it is refused. Use another field name, "
            + $"or delete every document with {(BitOperations.PopCount(held) == 1 ? "such a value" : "one of these values")} and commit first.");
    }
}

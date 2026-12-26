using Rowles.LeanCorpus.Annotations;
using System.Collections.ObjectModel;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Immutable runtime metadata captured by a segment reader. Persisted metadata remains
/// represented by the mutable <see cref="SegmentInfo"/> DTO.
/// </summary>
public sealed class SegmentDescriptor
{
    internal SegmentDescriptor(SegmentInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        info.Validate();
        SegmentInfo snapshot = info.DeepCopy();

        SegmentId = snapshot.SegmentId;
        DocCount = snapshot.DocCount;
        LiveDocCount = snapshot.LiveDocCount;
        TotalBytes = snapshot.TotalBytes;
        CodecBytes = new ReadOnlyDictionary<string, long>(snapshot.CodecBytes);
        CommitGeneration = snapshot.CommitGeneration;
        IsCompoundFile = snapshot.IsCompoundFile;
        HasPositionContract = snapshot.HasPositionContract;
        FieldNames = snapshot.FieldNames.AsReadOnly();
        IndexSortFields = snapshot.IndexSortFields?.AsReadOnly();
        FormatVersions = snapshot.FormatVersions is { } versions ? new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(versions, StringComparer.Ordinal)) : null;
        VectorFields = snapshot.VectorFields.AsReadOnly();
        SpatialFields = snapshot.SpatialFields.AsReadOnly();
        DelGeneration = snapshot.DelGeneration;
#pragma warning disable CS0618 // Deprecated sequence ranges stay supported until 5.0 (ADR061).
        MinSequenceNumber = snapshot.MinSequenceNumber;
        MaxSequenceNumber = snapshot.MaxSequenceNumber;
#pragma warning restore CS0618
        EarliestSoftDeleteTimestamp = snapshot.EarliestSoftDeleteTimestamp;
    }

    internal bool HasPositionContract { get; }

    /// <summary>Whether 4.3 or later wrote this segment, and so recorded the version of each of its files (ADR067).</summary>
    internal bool HasFormatVersions => FormatVersions is not null;

    /// <summary>Gets the recorded format version of each file, by file name after the segment ID.</summary>
    internal IReadOnlyDictionary<string, int>? FormatVersions { get; }

    /// <summary>Whether the segment was written with a file that has this suffix. Unknown, so false, for older segments.</summary>
    internal bool RecordsFile(string suffix) => FormatVersions?.ContainsKey(suffix) == true;

    /// <summary>Gets the unique segment identifier.</summary>
    public string SegmentId { get; }

    /// <summary>Gets the physical document count, including deleted documents.</summary>
    public int DocCount { get; }

    /// <summary>Gets the live document count captured for this reader.</summary>
    public int LiveDocCount { get; }

    /// <summary>Gets the bytes of the data files captured for this reader. Metadata, deletion and statistics files do not count.</summary>
    public long TotalBytes { get; }

    /// <summary>Gets immutable byte counts grouped by file extension.</summary>
    public IReadOnlyDictionary<string, long> CodecBytes { get; }

    /// <summary>Gets the fraction of documents currently deleted from this segment.</summary>
    public double DeletionDensity => DocCount == 0 ? 0 : 1.0 - (double)LiveDocCount / DocCount;

    /// <summary>Gets the commit generation at which this segment was created.</summary>
    public int CommitGeneration { get; }

    /// <summary>Gets whether immutable codec data is held in a compound file.</summary>
    public bool IsCompoundFile { get; }

    /// <summary>Gets the immutable names of indexed fields in this segment.</summary>
    public IReadOnlyList<string> FieldNames { get; }

    /// <summary>Gets the immutable index-sort key, or null when the segment is unsorted.</summary>
    public IReadOnlyList<string>? IndexSortFields { get; }

    /// <summary>Gets immutable vector field metadata.</summary>
    public IReadOnlyList<VectorFieldInfo> VectorFields { get; }

    /// <summary>Gets immutable spatial field metadata.</summary>
    public IReadOnlyList<SpatialFieldInfo> SpatialFields { get; }

    /// <summary>Gets the deletion generation selected by this reader, or null for legacy state.</summary>
    public int? DelGeneration { get; }

    /// <summary>Gets the inclusive lower sequence-number bound, when sequence tracking is enabled.</summary>
    [RemoveIn("5.0.0")]
    [Obsolete("Sequence ranges record flush order, not admission order, and nothing reads them. They will be removed in 5.0; see ADR061.")]
    public long? MinSequenceNumber { get; }

    /// <summary>Gets the inclusive upper sequence-number bound, when sequence tracking is enabled.</summary>
    [RemoveIn("5.0.0")]
    [Obsolete("Sequence ranges record flush order, not admission order, and nothing reads them. They will be removed in 5.0; see ADR061.")]
    public long? MaxSequenceNumber { get; }

    /// <summary>Gets the earliest soft-delete timestamp captured for this segment.</summary>
    public long? EarliestSoftDeleteTimestamp { get; }
}

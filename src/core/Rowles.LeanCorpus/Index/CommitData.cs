namespace Rowles.LeanCorpus.Index;

internal sealed class CommitData
{
    public List<string> Segments { get; set; } = [];

    /// <summary>
    /// Per-commit mutable segment state. Null is reserved for legacy commit files
    /// written before deletion state became commit-scoped.
    /// </summary>
    public List<SegmentCommitState>? SegmentStates { get; set; }

    public int Generation { get; set; }

    public long ContentToken { get; set; }

    /// <summary>
    /// The analysis identity of every analysed field, by field name (ADR051). Null for commits written
    /// before identities were recorded; such an index's analysis is unknown.
    /// </summary>
    public Dictionary<string, string>? FieldAnalysisIdentities { get; set; }

    /// <summary>
    /// The usage declared for every field the index knows (ADR060). Null for commits written before
    /// usages were recorded.
    /// </summary>
    public Dictionary<string, Indexer.FieldUsage>? FieldUsages { get; set; }

    internal SegmentCommitState? GetSegmentState(int index)
        => SegmentStates is null ? null : SegmentStates[index];

    /// <summary>
    /// Validates invariants after deserialisation. Throws <see cref="InvalidDataException"/>
    /// when required fields are missing, empty, or out of range.
    /// </summary>
    internal void Validate()
    {
        if (Segments is null)
            throw new InvalidDataException("Commit data has a null Segments list.");
        if (Generation < 0)
            throw new InvalidDataException($"Commit data has a negative Generation ({Generation}).");
        if (FieldAnalysisIdentities is not null)
        {
            foreach (var (field, identity) in FieldAnalysisIdentities)
            {
                if (string.IsNullOrEmpty(field) || string.IsNullOrEmpty(identity))
                    throw new InvalidDataException("Commit data has an empty field name or analysis identity.");
            }
        }

        if (FieldUsages is not null)
        {
            foreach (var (field, usage) in FieldUsages)
            {
                if (string.IsNullOrEmpty(field) || (usage & ~Indexer.FieldUsages.All) != 0)
                    throw new InvalidDataException("Commit data has an empty field name or an unknown field usage.");
            }
        }
        if (SegmentStates is null)
            return;

        if (SegmentStates.Count != Segments.Count)
            throw new InvalidDataException("Commit data must contain exactly one segment state for each segment.");

        for (int i = 0; i < SegmentStates.Count; i++)
        {
            var state = SegmentStates[i];
            if (state is null)
                throw new InvalidDataException($"Commit data contains null state for segment at index {i}.");
            state.Validate();
            if (!string.Equals(Segments[i], state.SegmentId, StringComparison.Ordinal))
                throw new InvalidDataException($"Commit segment state at index {i} names '{state.SegmentId}', expected '{Segments[i]}'.");
        }
    }
}

internal sealed class SegmentCommitState
{
    public string SegmentId { get; set; } = string.Empty;

    public int? DelGeneration { get; set; }

    public int LiveDocCount { get; set; }

    public long? EarliestSoftDeleteTimestamp { get; set; }

    /// <summary>
    /// The CRC-32 of the segment's <c>.seg</c> file (ADR067). Null for commits written before it was recorded.
    /// </summary>
    public uint? MetadataChecksum { get; set; }

    internal static SegmentCommitState FromSegmentInfo(Segment.SegmentInfo segment)
        => new()
        {
            SegmentId = segment.SegmentId,
            DelGeneration = segment.DelGeneration,
            LiveDocCount = segment.LiveDocCount,
            EarliestSoftDeleteTimestamp = segment.EarliestSoftDeleteTimestamp,
            MetadataChecksum = segment.MetadataChecksum
        };

    internal void ApplyTo(Segment.SegmentInfo segment)
    {
        if (!string.Equals(SegmentId, segment.SegmentId, StringComparison.Ordinal))
            throw new InvalidDataException($"Commit state names segment '{SegmentId}', but metadata names '{segment.SegmentId}'.");
        if (MetadataChecksum is { } expected && segment.MetadataChecksum is { } actual && actual != expected)
            throw new InvalidDataException($"Segment metadata file '{SegmentId}.seg' is damaged: its checksum is {actual:x8}, but the commit records {expected:x8}.");
        if (LiveDocCount > segment.DocCount)
            throw new InvalidDataException($"Commit state for segment '{SegmentId}' has LiveDocCount={LiveDocCount}, greater than DocCount={segment.DocCount}.");

        segment.DelGeneration = DelGeneration;
        segment.LiveDocCount = LiveDocCount;
        segment.EarliestSoftDeleteTimestamp = EarliestSoftDeleteTimestamp;
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(SegmentId))
            throw new InvalidDataException("Commit segment state has a null or empty SegmentId.");
        if (DelGeneration is < 0)
            throw new InvalidDataException($"Commit segment state for '{SegmentId}' has a negative deletion generation.");
        if (LiveDocCount < 0)
            throw new InvalidDataException($"Commit segment state for '{SegmentId}' has a negative LiveDocCount.");
        if (EarliestSoftDeleteTimestamp is < 0)
            throw new InvalidDataException($"Commit segment state for '{SegmentId}' has a negative soft-delete timestamp.");
    }
}

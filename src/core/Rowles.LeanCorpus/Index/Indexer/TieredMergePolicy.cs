namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Merges segments of a similar size once a size tier holds <see cref="SegmentsPerTier"/> of them, and
/// reclaims space from segments with many deleted documents.
/// </summary>
/// <remarks>
/// Tiers grow by a factor of <see cref="SegmentsPerTier"/> from <see cref="FloorSegmentMB"/>, so each byte is
/// rewritten about once per tier. Before 4.2.2 the policy counted every segment together, so it merged the
/// whole index whenever ten segments existed, and a deletion merge took in every segment too.
/// </remarks>
public sealed class TieredMergePolicy : IMergePolicy, ISoftDeleteAwareMergePolicy
{
    /// <summary>Segments smaller than this value are treated as this size for tier budgeting.</summary>
    public double FloorSegmentMB { get; init; } = 2;

    /// <summary>Target number of segments allowed per logarithmic size tier.</summary>
    public int SegmentsPerTier { get; init; }

    /// <summary>Maximum number of source segments in one merge.</summary>
    public int MaxMergeAtOnce { get; init; }

    /// <summary>Maximum normal merged-segment size.</summary>
    public double MaxMergedSegmentMB { get; init; } = 5 * 1024;

    /// <summary>
    /// Deletion percentage that makes a segment eligible for reclamation. Soft-deleted documents that must
    /// still be kept do not count, because a merge cannot remove them yet.
    /// </summary>
    public double DeletesPctAllowed { get; init; } = 20;

    /// <summary>Initialises a byte-aware tiered policy.</summary>
    public TieredMergePolicy(int mergeThreshold = 10)
    {
        if (mergeThreshold < 2)
            throw new ArgumentOutOfRangeException(nameof(mergeThreshold));
        SegmentsPerTier = mergeThreshold;
        MaxMergeAtOnce = mergeThreshold;
    }

    /// <inheritdoc/>
    public IReadOnlyList<SegmentInfo> FindMerges(
        IReadOnlyList<SegmentInfo> segments,
        IReadOnlySet<string> protectedSegmentIds)
        => Select(segments, protectedSegmentIds, softDeleteCutoffMilliseconds: null);

    /// <inheritdoc/>
    IReadOnlyList<SegmentInfo> ISoftDeleteAwareMergePolicy.FindMerges(
        IReadOnlyList<SegmentInfo> segments,
        IReadOnlySet<string> protectedSegmentIds,
        long? softDeleteCutoffMilliseconds)
        => Select(segments, protectedSegmentIds, softDeleteCutoffMilliseconds);

    private IReadOnlyList<SegmentInfo> Select(
        IReadOnlyList<SegmentInfo> segments,
        IReadOnlySet<string> protectedSegmentIds,
        long? softDeleteCutoffMilliseconds)
    {
        var candidates = new List<SegmentInfo>(segments.Count);
        foreach (var segment in segments)
        {
            if (!protectedSegmentIds.Contains(segment.SegmentId))
                candidates.Add(segment);
        }

        if (candidates.Count < 2)
            return Array.Empty<SegmentInfo>();

        candidates.Sort(static (left, right) => EffectiveBytes(left).CompareTo(EffectiveBytes(right)));
        double floorBytes = Math.Max(1, FloorSegmentMB * 1024 * 1024);
        double maxMergedBytes = MaxMergedSegmentMB * 1024 * 1024;

        return FindSizeMerge(candidates, floorBytes, maxMergedBytes)
            ?? FindDeletionMerge(candidates, floorBytes, maxMergedBytes, softDeleteCutoffMilliseconds)
            ?? (IReadOnlyList<SegmentInfo>)Array.Empty<SegmentInfo>();
    }

    // Merges the smallest segments of the lowest tier that is full. Segments of at least half the
    // maximum size are left out: merging them would soon pass the maximum.
    private SegmentInfo[]? FindSizeMerge(List<SegmentInfo> sortedCandidates, double floorBytes, double maxMergedBytes)
    {
        var tiers = GroupSegmentsByTier(sortedCandidates, floorBytes, maxMergedBytes);
        foreach (var members in tiers.Values)
        {
            if (members.Count < SegmentsPerTier)
                continue;

            var selection = new List<SegmentInfo>(Math.Min(MaxMergeAtOnce, members.Count));
            double total = 0;
            foreach (var segment in members)
            {
                if (selection.Count == MaxMergeAtOnce)
                    break;
                long bytes = EffectiveBytes(segment);
                if (total + bytes > maxMergedBytes)
                    break;
                selection.Add(segment);
                total += bytes;
            }

            if (selection.Count >= 2)
                return [.. selection];
        }

        return null;
    }

    private SortedDictionary<int, List<SegmentInfo>> GroupSegmentsByTier(
        List<SegmentInfo> sortedCandidates, double floorBytes, double maxMergedBytes)
    {
        var tiers = new SortedDictionary<int, List<SegmentInfo>>();
        foreach (var segment in sortedCandidates)
        {
            long bytes = EffectiveBytes(segment);
            if (bytes >= maxMergedBytes / 2)
                continue;
            int tier = Tier(bytes, floorBytes);
            if (!tiers.TryGetValue(tier, out var members))
            {
                members = [];
                tiers.Add(tier, members);
            }
            members.Add(segment);
        }
        return tiers;
    }

    // Rewrites the segment with the most reclaimable deletes, together with the smallest other segment
    // because a merge needs two sources. The partner must be in the same size tier or a lower one, so a
    // small segment's deletes never cause a large segment to be rewritten. Before 4.2.2 a deletion merge
    // took in every segment.
    private SegmentInfo[]? FindDeletionMerge(
        List<SegmentInfo> sortedCandidates, double floorBytes, double maxMergedBytes, long? softDeleteCutoffMilliseconds)
    {
        SegmentInfo? worst = null;
        foreach (var segment in sortedCandidates)
        {
            if (segment.DeletionDensity * 100 < DeletesPctAllowed || KeepsSoftDeletes(segment, softDeleteCutoffMilliseconds))
                continue;
            if (worst is null || segment.DeletionDensity > worst.DeletionDensity)
                worst = segment;
        }

        if (worst is null)
            return null;

        foreach (var partner in sortedCandidates)
        {
            if (ReferenceEquals(partner, worst))
                continue;
            if (EffectiveBytes(worst) + EffectiveBytes(partner) > maxMergedBytes
                || Tier(EffectiveBytes(partner), floorBytes) > Tier(EffectiveBytes(worst), floorBytes))
            {
                return null;
            }

            return [partner, worst];
        }

        return null;
    }

    // A segment holding soft deletes newer than the cutoff would keep them through a merge, still look
    // deleted afterwards and be merged again at every commit until they expire.
    private static bool KeepsSoftDeletes(SegmentInfo segment, long? softDeleteCutoffMilliseconds)
        => segment.EarliestSoftDeleteTimestamp is long earliest
            && (softDeleteCutoffMilliseconds is not long cutoff || earliest > cutoff);

    // Tier boundaries sit a quarter of a tier below each power of SegmentsPerTier, so a merged segment
    // a little smaller than SegmentsPerTier times its sources still moves up a tier.
    private int Tier(long bytes, double floorBytes)
        => (int)Math.Floor(Math.Log(Math.Max(floorBytes, bytes) / floorBytes, SegmentsPerTier) + 0.25);

    private static long EffectiveBytes(SegmentInfo segment)
    {
        long bytes = segment.TotalBytes > 0 ? segment.TotalBytes : (long)segment.DocCount * 256;
        if (segment.DocCount == 0)
            return bytes;
        // Bytes times documents does not fit in 64 bits for a very large segment.
        return Math.Max(1, (long)((Int128)bytes * segment.LiveDocCount / segment.DocCount));
    }
}

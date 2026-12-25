using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// A merge policy that is told which soft-deleted documents a merge can remove. The writer calls this
/// overload when a policy implements it; <see cref="IMergePolicy.FindMerges"/> stays the public contract.
/// </summary>
internal interface ISoftDeleteAwareMergePolicy
{
    /// <summary>Returns the segments to merge, as <see cref="IMergePolicy.FindMerges"/> does.</summary>
    /// <param name="segments">All currently committed segments.</param>
    /// <param name="protectedSegmentIds">Segment IDs that must not be selected.</param>
    /// <param name="softDeleteCutoffMilliseconds">
    /// Soft deletes at or before this Unix time in milliseconds can be removed by a merge; newer ones are
    /// kept. Null when the caller does not know the retention period.
    /// </param>
    IReadOnlyList<SegmentInfo> FindMerges(
        IReadOnlyList<SegmentInfo> segments,
        IReadOnlySet<string> protectedSegmentIds,
        long? softDeleteCutoffMilliseconds);
}

/// <summary>Asks a merge policy for segments that can be merged with each other.</summary>
internal static class MergePolicySelection
{
    /// <summary>
    /// Calls the policy with the soft-delete cutoff when it can use one. Segments may hold a spatial field of the same
    /// name with different kinds (ADR034), and merging those fails, so each set of segments that agree is offered alone.
    /// </summary>
    internal static IReadOnlyList<SegmentInfo> Find(
        IMergePolicy policy,
        IReadOnlyList<SegmentInfo> segments,
        IReadOnlySet<string> protectedSegmentIds,
        double softDeleteRetentionSeconds)
    {
        string[] spatialNames = segments
            .Where(segment => !protectedSegmentIds.Contains(segment.SegmentId))
            .SelectMany(static segment => segment.SpatialFields)
            .Select(static field => field.FieldName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (spatialNames.Length == 0)
            return Ask(policy, segments, protectedSegmentIds, softDeleteRetentionSeconds);

        var waiting = segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).ToList();
        while (true)
        {
            List<SegmentInfo> disagreeing = TakeAgreeing(waiting, spatialNames, out HashSet<string> agreeing);
            var others = new HashSet<string>(protectedSegmentIds, StringComparer.Ordinal);
            foreach (var segment in segments)
            {
                if (!agreeing.Contains(segment.SegmentId))
                    others.Add(segment.SegmentId);
            }

            var selected = Ask(policy, segments, others, softDeleteRetentionSeconds);
            if (selected.Count >= 2 || disagreeing.Count == 0)
                return selected;
            waiting = disagreeing;
        }
    }

    /// <summary>Collects the segments that agree with the first ones, and returns the rest.</summary>
    private static List<SegmentInfo> TakeAgreeing(
        List<SegmentInfo> segments, string[] spatialNames, out HashSet<string> agreeing)
    {
        agreeing = new HashSet<string>(StringComparer.Ordinal);
        var disagreeing = new List<SegmentInfo>();
        var kinds = new Dictionary<string, SpatialFieldKind>(StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            var own = new List<(string Name, SpatialFieldKind Kind)>();
            if (!segment.HasNothingToKeep)
            {
                foreach (string name in spatialNames)
                {
                    if (SpatialPointFieldCompatibility.TryGetKind(segment, name, out SpatialFieldKind kind))
                        own.Add((name, kind));
                }
            }

            if (own.Exists(field => kinds.TryGetValue(field.Name, out SpatialFieldKind kind) && kind != field.Kind))
            {
                disagreeing.Add(segment);
                continue;
            }

            agreeing.Add(segment.SegmentId);
            foreach (var (name, kind) in own)
                kinds[name] = kind;
        }
        return disagreeing;
    }

    private static IReadOnlyList<SegmentInfo> Ask(
        IMergePolicy policy,
        IReadOnlyList<SegmentInfo> segments,
        IReadOnlySet<string> protectedSegmentIds,
        double softDeleteRetentionSeconds)
    {
        if (policy is not ISoftDeleteAwareMergePolicy aware)
            return policy.FindMerges(segments, protectedSegmentIds);

        long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (long)(softDeleteRetentionSeconds * 1000);
        return aware.FindMerges(segments, protectedSegmentIds, cutoff);
    }
}

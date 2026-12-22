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

/// <summary>Calls a merge policy with the soft-delete cutoff when it can use one.</summary>
internal static class MergePolicySelection
{
    internal static IReadOnlyList<SegmentInfo> Find(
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

namespace Rowles.LeanCorpus.Tests.Core.Index.Indexer;

/// <summary>
/// Unit tests for <see cref="TieredMergePolicy"/>. Before 4.2.2 it counted every segment together, so it
/// merged the whole index whenever ten segments existed, and any deletion merge took in every segment.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
public sealed class TieredMergePolicyTests
{
    private const long MB = 1024 * 1024;
    private static readonly IReadOnlySet<string> None = new HashSet<string>();
    private int _next;

    private SegmentInfo Segment(long bytes, int docs = 1000, int live = -1, long? earliestSoftDelete = null) => new()
    {
        SegmentId = $"seg_{_next++}",
        DocCount = docs,
        LiveDocCount = live < 0 ? docs : live,
        TotalBytes = bytes,
        EarliestSoftDeleteTimestamp = earliestSoftDelete,
    };

    #region Size tiers

    [Fact(DisplayName = "TieredMergePolicy: nine segments of one size are left alone, ten are merged")]
    public void OneTier_MergesWhenFull()
    {
        var policy = new TieredMergePolicy();
        var segments = Enumerable.Range(0, 9).Select(_ => Segment(5 * MB)).ToList();
        Assert.Empty(policy.FindMerges(segments, None));

        segments.Add(Segment(5 * MB));
        Assert.Equal(10, policy.FindMerges(segments, None).Count);
    }

    [Fact(DisplayName = "TieredMergePolicy: ten small segments merge without the large one")]
    public void FullSmallTier_LeavesLargerSegmentsOut()
    {
        var policy = new TieredMergePolicy();
        var large = Segment(800 * MB);
        var segments = new List<SegmentInfo> { large };
        segments.AddRange(Enumerable.Range(0, 10).Select(_ => Segment(5 * MB)));

        var merge = policy.FindMerges(segments, None);

        Assert.Equal(10, merge.Count);
        Assert.DoesNotContain(large, merge);
    }

    [Fact(DisplayName = "TieredMergePolicy: a segment of 100 GB with 100 million documents is not taken for a small one")]
    public void VeryLargeSegment_IsNotMergedWithSmallOnes()
    {
        var policy = new TieredMergePolicy();
        var large = Segment(100 * 1024 * MB, docs: 100_000_000);
        var segments = new List<SegmentInfo> { large };
        segments.AddRange(Enumerable.Range(0, 9).Select(_ => Segment(MB)));
        Assert.Empty(policy.FindMerges(segments, None));

        segments.Add(Segment(MB));
        var merge = policy.FindMerges(segments, None);
        Assert.Equal(10, merge.Count);
        Assert.DoesNotContain(large, merge);
    }

    [Fact(DisplayName = "TieredMergePolicy: ten segments of different sizes are not merged together")]
    public void TenSegmentsAcrossTiers_AreNotMerged()
    {
        var policy = new TieredMergePolicy();
        long[] sizes = [3, 4, 5, 6, 40, 50, 60, 500, 600, 700];
        var segments = sizes.Select(size => Segment(size * MB)).ToList();

        Assert.Empty(policy.FindMerges(segments, None));
    }

    [Fact(DisplayName = "TieredMergePolicy: over 100 equal commits merges rewrite under 3 times the data indexed")]
    public void HundredCommits_RewriteUnderThreeTimesTheDataIndexed()
    {
        var policy = new TieredMergePolicy();
        var segments = new List<SegmentInfo>();
        long indexed = 0;
        long rewritten = 0;
        for (int commit = 0; commit < 100; commit++)
        {
            segments.Add(Segment(5 * MB));
            indexed += 5 * MB;
            while (policy.FindMerges(segments, None) is { Count: >= 2 } merge)
            {
                long bytes = merge.Sum(static segment => segment.TotalBytes);
                rewritten += bytes;
                segments.RemoveAll(merge.Contains);
                segments.Add(Segment(bytes, docs: merge.Sum(static segment => segment.DocCount)));
            }
        }

        // Counting every segment together rewrote about 6 times the data indexed.
        double amplification = (double)rewritten / indexed;
        Assert.True(amplification < 3, $"Merges rewrote {amplification:F1} times the data indexed.");
        Assert.True(segments.Count < 30, $"{segments.Count} segments remain.");
    }

    #endregion

    #region Deletes

    [Fact(DisplayName = "TieredMergePolicy: a deletion merge takes the deleted segment and the smallest other, not everything")]
    public void DeletionMerge_TakesTheDeletedSegmentAndOnePartner()
    {
        var policy = new TieredMergePolicy();
        var large = Segment(800 * MB);
        var deleted = Segment(6 * MB, docs: 100, live: 50);
        var smallest = Segment(3 * MB);
        var segments = new List<SegmentInfo> { large, Segment(5 * MB), deleted, smallest, Segment(4 * MB) };

        var merge = policy.FindMerges(segments, None);

        Assert.Equal(2, merge.Count);
        Assert.Contains(deleted, merge);
        Assert.Contains(smallest, merge);
    }

    [Fact(DisplayName = "TieredMergePolicy: a small segment's deletes never rewrite a larger segment")]
    public void DeletionMerge_NeverRewritesALargerTier()
    {
        var policy = new TieredMergePolicy();
        var segments = new List<SegmentInfo> { Segment(800 * MB, docs: 10_000, live: 9_999), Segment(1 * MB, docs: 1, live: 0) };

        Assert.Empty(policy.FindMerges(segments, None));
    }

    [Fact(DisplayName = "TieredMergePolicy: soft deletes still being kept do not start a merge, expired ones do")]
    public void KeptSoftDeletes_DoNotStartAMerge()
    {
        var policy = new TieredMergePolicy();
        long tenSecondsAgo = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 10_000;
        var softDeleted = Segment(6 * MB, docs: 100, live: 60, earliestSoftDelete: tenSecondsAgo);
        var segments = new List<SegmentInfo> { softDeleted, Segment(5 * MB) };

        // The writer's own call: kept for a day, so not yet removable.
        Assert.Empty(MergePolicySelection.Find(policy, segments, None, softDeleteRetentionSeconds: 86_400));
        // Without a retention period the policy assumes soft deletes are still kept.
        Assert.Empty(policy.FindMerges(segments, None));

        var merge = MergePolicySelection.Find(policy, segments, None, softDeleteRetentionSeconds: 1);
        Assert.Contains(softDeleted, merge);
    }

    [Fact(DisplayName = "TieredMergePolicy: protected segments are never selected")]
    public void ProtectedSegments_AreNeverSelected()
    {
        var policy = new TieredMergePolicy();
        var segments = Enumerable.Range(0, 10).Select(_ => Segment(5 * MB)).ToList();
        var held = new HashSet<string> { segments[0].SegmentId };

        Assert.Empty(policy.FindMerges(segments, held));
    }

    #endregion

    #region Settings

    [Fact(DisplayName = "TieredMergePolicy: SegmentsPerTier starts a merge and MaxMergeAtOnce limits it")]
    public void SegmentsPerTierAndMaxMergeAtOnce_AreIndependent()
    {
        var policy = new TieredMergePolicy { SegmentsPerTier = 4, MaxMergeAtOnce = 3 };
        List<SegmentInfo> segments = [.. Enumerable.Range(0, 3).Select(_ => Segment(5 * MB))];
        Assert.Empty(policy.FindMerges(segments, None));

        segments.Add(Segment(5 * MB));
        Assert.Equal(3, policy.FindMerges(segments, None).Count);
    }

    [Theory(DisplayName = "TieredMergePolicy: segments under FloorSegmentMB share a tier")]
    [InlineData(2, 0)]
    [InlineData(200, 10)]
    public void FloorSegmentMB_JoinsSmallTiers(double floor, int merged)
    {
        long[] sizes = [3, 4, 5, 6, 40, 50, 60, 70, 80, 90];
        var policy = new TieredMergePolicy { FloorSegmentMB = floor };

        Assert.Equal(merged, policy.FindMerges([.. sizes.Select(size => Segment(size * MB))], None).Count);
    }

    [Theory(DisplayName = "TieredMergePolicy: MaxMergedSegmentMB limits what one merge takes")]
    [InlineData(5120, 10)]
    [InlineData(300, 3)]
    [InlineData(150, 0)]
    public void MaxMergedSegmentMB_LimitsAMerge(double maximum, int merged)
    {
        var policy = new TieredMergePolicy { MaxMergedSegmentMB = maximum };

        Assert.Equal(merged, policy.FindMerges([.. Enumerable.Range(0, 10).Select(_ => Segment(100 * MB))], None).Count);
    }

    [Theory(DisplayName = "TieredMergePolicy: DeletesPctAllowed decides when deletes start a merge")]
    [InlineData(20, 2)]
    [InlineData(30, 2)]
    [InlineData(31, 0)]
    public void DeletesPctAllowed_StartsAMerge(double allowed, int merged)
    {
        var policy = new TieredMergePolicy { DeletesPctAllowed = allowed };

        Assert.Equal(merged, policy.FindMerges([Segment(5 * MB), Segment(5 * MB, live: 700)], None).Count);
    }

    #endregion
}

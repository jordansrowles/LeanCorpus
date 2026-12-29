namespace Rowles.LeanCorpus.Tests.Core.Index.Indexer;

/// <summary>
/// Unit tests for <see cref="LogByteSizeMergePolicy"/>.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
public sealed class LogByteSizeMergePolicyTests
{
    private static SegmentInfo MakeSegment(string id, int docCount)
        => new() { SegmentId = id, DocCount = docCount };

    private static readonly IReadOnlySet<string> EmptyProtected = new HashSet<string>();

    [Fact(DisplayName = "LogByteSizeMergePolicy: Default constructor sets threshold 10 and minMerge 1 MB")]
    public void DefaultConstructor_UsesDefaults()
    {
        var policy = new LogByteSizeMergePolicy();

        Assert.Empty(policy.FindMerges(Segments(9, 100), EmptyProtected));
        Assert.Equal(10, policy.FindMerges(Segments(10, 100), EmptyProtected).Count);

        // A segment counts as 256 bytes for each document: up to 1 MiB they are one group, and 2 MiB starts the next.
        const int mebibyte = 4096;
        Assert.Equal(10, policy.FindMerges([.. Segments(5, 1), .. Segments(5, mebibyte, "b")], EmptyProtected).Count);
        Assert.Empty(policy.FindMerges([.. Segments(5, 1), .. Segments(5, 2 * mebibyte, "b")], EmptyProtected));

        static List<SegmentInfo> Segments(int count, int documents, string name = "a") =>
            [.. Enumerable.Range(0, count).Select(i => MakeSegment(name + i, documents))];
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Custom threshold and minMergeMB are accepted")]
    public void CustomParameters_Accepted()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 5, minMergeMB: 2.0);
        Assert.NotNull(policy);
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Fewer segments than threshold returns empty")]
    public void FewerSegmentsThanThreshold_ReturnsEmpty()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 5);
        var segments = new List<SegmentInfo>
        {
            MakeSegment("s1", 100),
            MakeSegment("s2", 200),
        };

        var result = policy.FindMerges(segments, EmptyProtected);
        Assert.Empty(result);
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Segments equal to threshold but in different buckets returns empty")]
    public void EqualToThreshold_DifferentBuckets_ReturnsEmpty()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 3, minMergeMB: 1.0);
        var segments = new List<SegmentInfo>
        {
            MakeSegment("s1", 100),     // small, bucket 0
            MakeSegment("s2", 10000),   // larger, different bucket
            MakeSegment("s3", 20000),   // different bucket
        };

        var result = policy.FindMerges(segments, EmptyProtected);
        Assert.Empty(result);
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Sufficient segments in same bucket returns merge candidates")]
    public void SufficientSegments_SameBucket_ReturnsCandidates()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 3, minMergeMB: 1.0);
        var segments = new List<SegmentInfo>
        {
            MakeSegment("s1", 100),
            MakeSegment("s2", 200),
            MakeSegment("s3", 150),
        };

        var result = policy.FindMerges(segments, EmptyProtected);
        // The smallest first.
        Assert.Equal(["s1", "s3", "s2"], result.Select(static segment => segment.SegmentId));
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Returns at most mergeThreshold segments")]
    public void ReturnsAtMostThreshold()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 3, minMergeMB: 0.1);
        var segments = new List<SegmentInfo>();
        for (int i = 0; i < 20; i++)
            segments.Add(MakeSegment($"s{i}", 100));

        var result = policy.FindMerges(segments, EmptyProtected);
        Assert.Equal(3, result.Count);
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Protected segments are excluded")]
    public void ProtectedSegments_AreExcluded()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 2, minMergeMB: 0.1);
        var segments = new List<SegmentInfo>
        {
            MakeSegment("s1", 100),
            MakeSegment("s2", 100),
            MakeSegment("s3", 100),
        };
        var protectedIds = new HashSet<string> { "s1", "s3" };

        var result = policy.FindMerges(segments, protectedIds);
        Assert.Empty(result); // only s2 is unprotected, not enough
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Returns smallest segments in bucket first")]
    public void ReturnsSmallestFirst()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 3, minMergeMB: 0.1);
        var segments = new List<SegmentInfo>
        {
            MakeSegment("s1", 500),
            MakeSegment("s2", 100),
            MakeSegment("s3", 300),
        };

        var result = policy.FindMerges(segments, EmptyProtected);
        Assert.Equal(3, result.Count);
        Assert.Equal(100, result[0].DocCount); // smallest first
        Assert.Equal(300, result[1].DocCount);
        Assert.Equal(500, result[2].DocCount);
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Empty segments list returns empty")]
    public void EmptySegments_ReturnsEmpty()
    {
        var policy = new LogByteSizeMergePolicy();
        var result = policy.FindMerges([], EmptyProtected);
        Assert.Empty(result);
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Zero DocCount segments estimated as zero bytes")]
    public void ZeroDocCount_EstimatedZero()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 2, minMergeMB: 0.1);
        var segments = new List<SegmentInfo>
        {
            MakeSegment("s1", 0),
            MakeSegment("s2", 0),
        };

        var result = policy.FindMerges(segments, EmptyProtected);
        Assert.Equal(["s1", "s2"], result.Select(static segment => segment.SegmentId));

        // Without a lowest size, only segments of no size at all stay in the first group.
        policy = new LogByteSizeMergePolicy(mergeThreshold: 2, minMergeMB: 1.0 / 1024 / 1024);
        Assert.Equal(2, policy.FindMerges(segments, EmptyProtected).Count);
        Assert.Empty(policy.FindMerges([MakeSegment("s1", 0), MakeSegment("s2", 1)], EmptyProtected));
    }

    [Fact(DisplayName = "LogByteSizeMergePolicy: Implements IMergePolicy")]
    public void ImplementsIMergePolicy()
    {
        Assert.True(typeof(LogByteSizeMergePolicy).IsAssignableTo(typeof(IMergePolicy)));
    }
}

using Xunit;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public class MergePolicyTests
{
    [Fact]
    public void TieredMergePolicy_DefaultConstructor()
    {
        var policy = new TieredMergePolicy();
        Assert.NotNull(policy);
        Assert.True(policy is IMergePolicy);
    }

    [Fact]
    public void TieredMergePolicy_CustomThreshold()
    {
        var policy = new TieredMergePolicy(mergeThreshold: 5);
        Assert.Empty(policy.FindMerges(Segments(4), new HashSet<string>()));
        Assert.Equal(5, policy.FindMerges(Segments(5), new HashSet<string>()).Count);
        Assert.Empty(new TieredMergePolicy().FindMerges(Segments(5), new HashSet<string>()));
    }

    [Fact]
    public void LogByteSizeMergePolicy_DefaultConstructor()
    {
        var policy = new LogByteSizeMergePolicy();
        Assert.NotNull(policy);
        Assert.True(policy is IMergePolicy);
    }

    [Fact]
    public void LogByteSizeMergePolicy_CustomParameters()
    {
        var policy = new LogByteSizeMergePolicy(mergeThreshold: 5, minMergeMB: 2.0);
        Assert.Empty(policy.FindMerges(Segments(4), new HashSet<string>()));
        Assert.Equal(5, policy.FindMerges(Segments(5), new HashSet<string>()).Count);
        Assert.Empty(new LogByteSizeMergePolicy().FindMerges(Segments(5), new HashSet<string>()));
    }

    [Fact]
    public void NoMergePolicy_InstanceIsNonNull()
    {
        Assert.NotNull(NoMergePolicy.Instance);
        Assert.Same(NoMergePolicy.Instance, NoMergePolicy.Instance);
        Assert.True(NoMergePolicy.Instance is IMergePolicy);
    }

    [Fact]
    public void NoMergePolicy_FindMergesReturnsEmpty()
    {
        var result = NoMergePolicy.Instance.FindMerges(Segments(40), new HashSet<string>());
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    private static SegmentInfo[] Segments(int count)
        => [.. Enumerable.Range(0, count).Select(static i => new SegmentInfo
        {
            SegmentId = $"seg_{i}", DocCount = 100, LiveDocCount = 100, TotalBytes = 1_000,
        })];
}

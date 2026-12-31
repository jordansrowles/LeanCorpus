using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>An application can write its own merge policy, and that policy can give a wrong answer.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class MergePolicyAnswerTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "merge-answer-");

    public MergePolicyAnswerTests() => Directory.CreateDirectory(_path);

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_path);

    [Theory(DisplayName = "Merge policy: Segments that are repeated, unknown or protected are left out of a merge")]
    [InlineData("0,0", 3)]
    [InlineData("0,other", 3)]
    [InlineData("other,other", 3)]
    [InlineData("0,held", 3)]
    [InlineData("1,0,0,other", 2)]
    [InlineData("copy 0,copy 1", 2)]
    public void WrongAnswer(string answer, int segmentsLeft)
    {
        using var directory = new MMapDirectory(_path);
        var policy = new FixedAnswer(answer);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = policy, MaxConcurrentMerges = 1 });
        for (int i = 0; i < 3; i++)
        {
            writer.AddDocument(Doc(i));
            writer.Commit();
        }

        string[] before = [.. writer.CommittedSegments.Select(static segment => segment.SegmentId)];
        lock (writer.WriteLock)
        {
            policy.Remaining = 1;
            policy.Held = writer.CommittedSegments[2].SegmentId;
            writer.ReservedMergeSegments.Add(policy.Held);
            MergeScheduler.ScheduleBackgroundMerge(writer);
        }
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.ReservedMergeSegments.Remove(policy.Held);
        Assert.Equal(0, policy.Remaining);
        Assert.Equal(segmentsLeft, writer.CommittedSegments.Count);
        if (segmentsLeft == before.Length)
            Assert.Equal(before, writer.CommittedSegments.Select(static segment => segment.SegmentId));
        AssertEveryDocumentOnce(writer, directory);
    }

    [Fact(DisplayName = "Merge policy: Copies of segments are merged in place of the originals")]
    public void CopiesOfSegments()
    {
        using var directory = new MMapDirectory(_path);
        List<SegmentInfo> segments;
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
        {
            for (int i = 0; i < 3; i++)
            {
                writer.AddDocument(Doc(i));
                writer.Commit();
            }
            segments = [.. writer.CommittedSegments];
        }

        int ordinal = 10;
        var policy = new FixedAnswer("copy 0,copy 1") { Remaining = 1 };
        var merged = new SegmentMerger(directory, policy, softDeleteRetentionSeconds: 0).MaybeMerge(segments, ref ordinal);

        Assert.Equal(["seg_2", "seg_10"], merged.Select(static segment => segment.SegmentId));
        Assert.Equal(3, merged.Sum(static segment => segment.DocCount));
    }

    private static void AssertEveryDocumentOnce(IndexWriter writer, MMapDirectory directory)
    {
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        for (int i = 0; i < 3; i++)
            Assert.Equal(1, searcher.Search(new TermQuery("id", $"d{i}"), 10).TotalHits);
        Assert.Equal(3, searcher.Search(new MatchAllDocsQuery(), 10).TotalHits);
    }

    private static LeanDocument Doc(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"d{id}"));
        return document;
    }

    private sealed class FixedAnswer(string answer) : IMergePolicy
    {
        internal int Remaining { get; set; }

        internal string? Held { get; set; }

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
        {
            if (Remaining == 0)
                return [];
            Remaining--;
            return [.. answer.Split(',').Select(part => part switch
            {
                "other" => new SegmentInfo { SegmentId = "seg_99", DocCount = 1, LiveDocCount = 1 },
                "held" => segments.First(segment => segment.SegmentId == Held),
                _ when part.StartsWith("copy ", StringComparison.Ordinal) => segments[int.Parse(part[5..])].DeepCopy(),
                _ => segments[int.Parse(part)],
            })];
        }
    }
}

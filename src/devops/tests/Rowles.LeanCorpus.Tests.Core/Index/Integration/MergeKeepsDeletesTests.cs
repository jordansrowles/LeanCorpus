using System.Globalization;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A background merge whose sources gain deletes while it runs is kept, and the deletes move to its output.
/// Each delete is applied after the merge has captured its sources and before it can publish its result.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class MergeKeepsDeletesTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public MergeKeepsDeletesTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<bool, bool> Layouts => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    [Theory(DisplayName = "Merge keeps deletes: Hard and soft deletes made during a merge reach its output")]
    [MemberData(nameof(Layouts))]
    public void DeletesDuringMerge_ReachTheOutput(bool useCompoundFile, bool sorted)
    {
        string path = NewPath($"kinds-{useCompoundFile}-{sorted}");
        var policy = new OnDemandMergePolicy();
        using var directory = new MMapDirectory(path);
        var config = Config(policy);
        config.UseCompoundFile = useCompoundFile;
        if (sorted)
            config.IndexSort = new IndexSort(SortField.Numeric("rank", descending: true));
        using (var writer = new IndexWriter(directory, config))
        {
            for (int segment = 0; segment < 3; segment++)
            {
                for (int i = 0; i < 4; i++)
                    writer.AddDocument(Document(segment * 4 + i));
                writer.Commit();
            }

            // Already deleted when the merge starts: one dropped by it, two kept for their retention time.
            writer.DeleteDocuments(new TermQuery("id", "0"));
            writer.SoftDeleteDocuments(new TermQuery("id", "1"));
            writer.SoftDeleteDocuments(new TermQuery("id", "5"));
            writer.Commit();

            MergeWhile(writer, policy, () =>
            {
                writer.DeleteDocuments(new TermQuery("id", "2"));
                writer.DeleteDocuments(new TermQuery("id", "9"));
                writer.SoftDeleteDocuments(new TermQuery("id", "6"));
                writer.DeleteDocuments(new TermQuery("id", "5"));
                writer.Commit();
            });

            var merged = Assert.Single(writer.CommittedSegments);
            Assert.Equal(11, merged.DocCount);
            Assert.Equal(6, merged.LiveDocCount);
            writer.Commit();
        }

        Assert.Equal([3, 4, 7, 8, 10, 11], LiveIds(path));
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal([1, 6], Enumerable.Range(0, reader.MaxDoc)
            .Where(doc => reader.IsSoftDeleted(doc, out _))
            .Select(doc => Id(searcher, doc)).Order());
        var check = IndexValidator.Check(new MMapDirectory(path));
        Assert.True(check.IsHealthy, string.Join("; ", check.Issues));
    }

    [Fact(DisplayName = "Merge keeps deletes: Deletes still queued at adoption apply once")]
    public void QueuedDeletesAndAppliedDeletes_BothHold()
    {
        string path = NewPath("queued");
        var policy = new OnDemandMergePolicy();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, Config(policy)))
        {
            AddSegments(writer, 3, 2);
            MergeWhile(writer, policy, () =>
            {
                writer.DeleteDocuments(new TermQuery("id", "0"));
                _ = writer.GetNrtSegments();
                // Queued only: the replacement is admitted after the delete and must survive it.
                writer.UpdateDocument("id", "3", Document(3));
            });
            writer.Commit();
        }

        Assert.Equal([1, 2, 3, 4, 5], LiveIds(path));
    }

    [Fact(DisplayName = "Merge keeps deletes: Every document deleted during the merge leaves nothing live")]
    public void EveryDocumentDeletedDuringMerge_LeavesNothingLive()
    {
        string path = NewPath("all");
        var policy = new OnDemandMergePolicy();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, Config(policy)))
        {
            AddSegments(writer, 2, 2);
            MergeWhile(writer, policy, () =>
            {
                writer.DeleteDocuments(new MatchAllDocsQuery());
                writer.Commit();
            });
            writer.Commit();
            writer.AddDocument(Document(9));
            writer.Commit();
        }

        Assert.Equal([9], LiveIds(path));
    }

    [Fact(DisplayName = "Merge keeps deletes: A parent deleted during the merge hides its block, then drops it")]
    public void ParentDeletedDuringMerge_HidesThenDropsItsBlock()
    {
        string path = NewPath("block");
        var policy = new OnDemandMergePolicy();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, Config(policy, maxBufferedDocs: 8)))
        {
            writer.AddDocumentBlock([Child("needle"), Document(1)]);
            writer.Commit();
            writer.AddDocumentBlock([Child("needle"), Document(2)]);
            writer.Commit();
            MergeWhile(writer, policy, () =>
            {
                writer.DeleteDocuments(new TermQuery("id", "1"));
                writer.Commit();
            });
            writer.Commit();
            Assert.Equal([2], ParentIds(path));

            writer.AddDocumentBlock([Child("needle"), Document(3)]);
            writer.ForceMerge(1);
        }

        Assert.Equal([2, 3], ParentIds(path));
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(4, Assert.Single(searcher.GetSegmentReaders()).MaxDoc);
    }

    [Fact(DisplayName = "Merge keeps deletes: Steady deletes no longer stop merges from finishing")]
    public void SteadyDeletes_DoNotStopMerges()
    {
        string path = NewPath("steady");
        var policy = new OnDemandMergePolicy();
        var random = new Random(7319); // NOSONAR: a fixed seed keeps the test repeatable.
        var live = new SortedSet<int>();
        int next = 0;
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, Config(policy)))
        {
            for (int round = 0; round < 25; round++)
            {
                for (int segment = 0; segment < 3; segment++)
                {
                    for (int i = 0; i < 5; i++)
                    {
                        writer.AddDocument(Document(next));
                        live.Add(next++);
                    }
                    writer.Commit();
                }

                MergeWhile(writer, policy, () =>
                {
                    for (int i = 0; i < 4; i++)
                    {
                        int id = live.ElementAt(random.Next(live.Count));
                        string text = id.ToString(CultureInfo.InvariantCulture);
                        switch (random.Next(3))
                        {
                            case 0: writer.UpdateDocument("id", text, Document(id)); break;
                            case 1: writer.SoftDeleteDocuments(new TermQuery("id", text)); live.Remove(id); break;
                            default: writer.DeleteDocuments(new TermQuery("id", text)); live.Remove(id); break;
                        }
                    }
                    if (random.Next(2) == 0)
                        writer.Commit();
                    else
                        _ = writer.GetNrtSegments();
                });
                writer.Commit();

                Assert.Equal(live, LiveIds(path));
            }
        }

        Assert.Equal(live, LiveIds(path));
    }

    [Theory(DisplayName = "Merge keeps deletes: Output is refused when a delete it acted on was undone")]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoneDelete_RefusesTheOutput(bool becameSoft)
    {
        string path = NewPath($"undone-{becameSoft}");
        using var directory = new MMapDirectory(path);
        var captured = new SegmentInfo { SegmentId = "seg_0", DocCount = 3, LiveDocCount = 2, DelGeneration = 2 };
        var deleted = new LiveDocs(3);
        deleted.Delete(1);
        LiveDocs.Serialise(Path.Combine(path, "seg_0_gen_2.del"), deleted);
        var current = new SegmentInfo { SegmentId = "seg_0", DocCount = 3, LiveDocCount = 3 };
        if (becameSoft)
        {
            var soft = new LiveDocs(3);
            soft.SoftDelete(1, 5000);
            LiveDocs.Serialise(Path.Combine(path, "seg_0_gen_1.del"), soft);
            current.LiveDocCount = 2;
            current.DelGeneration = 1;
            current.EarliestSoftDeleteTimestamp = 5000;
        }
        var merged = new SegmentInfo { SegmentId = "seg_1", DocCount = 2, LiveDocCount = 2 };

        bool kept = DeletionApplier.CarryDeletions(path, [captured],
            new Dictionary<string, SegmentInfo> { ["seg_0"] = current }, merged,
            new Dictionary<string, int[]> { ["seg_0"] = [0, -1, 1] }, commitGeneration: 1);

        Assert.False(kept);
        Assert.Equal(2, merged.LiveDocCount);
        Assert.Empty(Directory.GetFiles(path, "seg_1*"));
    }

    /// <summary>Merges every segment into one and runs <paramref name="duringMerge"/> after the sources are captured.</summary>
    private static void MergeWhile(IndexWriter writer, OnDemandMergePolicy policy, Action duringMerge)
    {
        string[] sources = [.. writer.CommittedSegments.Select(static segment => segment.SegmentId)];
        int starts = 0;
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeStarting = () =>
        {
            if (Interlocked.Increment(ref starts) == 1)
                duringMerge();
        };
        policy.Enabled = true;
        MergeScheduler.ScheduleBackgroundMerge(writer);
        writer.WaitForMerges(TestContext.Current.CancellationToken);

        Assert.Equal(1, starts);
        Assert.DoesNotContain(writer.CommittedSegments, segment => sources.Contains(segment.SegmentId));
    }

    private static void AddSegments(IndexWriter writer, int segments, int documentsEach)
    {
        for (int id = 0; id < segments * documentsEach; id++)
        {
            writer.AddDocument(Document(id));
            if ((id + 1) % documentsEach == 0)
                writer.Commit();
        }
    }

    private string NewPath(string name)
    {
        string path = Path.Combine(_fixture.Path, $"merge-keeps-deletes-{name}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static IndexWriterConfig Config(IMergePolicy policy, int maxBufferedDocs = 100) => new()
    {
        MergePolicy = policy,
        MaxBufferedDocs = maxBufferedDocs,
        MaxConcurrentMerges = 1,
        SoftDeletesEnabled = true,
        SoftDeleteRetentionSeconds = 3600,
        DurableCommits = false,
    };

    private static int[] LiveIds(string path)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var hits = searcher.Search(new MatchAllDocsQuery(), 1000, TestContext.Current.CancellationToken);
        return [.. hits.ScoreDocs.Select(hit => Id(searcher, hit.DocId)).Order()];
    }

    private static int[] ParentIds(string path)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var hits = searcher.Search(new BlockJoinQuery(new TermQuery("body", "needle")), 10, TestContext.Current.CancellationToken);
        return [.. hits.ScoreDocs.Select(hit => Id(searcher, hit.DocId)).Order()];
    }

    private static int Id(IndexSearcher searcher, int doc)
        => int.Parse(searcher.GetStoredFields(doc)["id"][0], CultureInfo.InvariantCulture);

    private static LeanDocument Document(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture)));
        document.Add(new NumericField("rank", id * 7 % 11));
        return document;
    }

    private static LeanDocument Child(string body)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", body));
        return document;
    }

    private sealed class OnDemandMergePolicy : IMergePolicy
    {
        public bool Enabled { get; set; }

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
        {
            if (!Enabled) return [];
            Enabled = false;
            return segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).ToArray();
        }
    }
}

using System.Globalization;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// <see cref="IndexWriter.Compact"/> and <c>ForceMerge(1)</c> on an index that is already one segment
/// rewrite it exactly when that removes deleted documents.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class LoneSegmentReclaimTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public LoneSegmentReclaimTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<bool, bool> Layouts => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    [Theory(DisplayName = "Lone segment: Hard deletes are reclaimed once")]
    [MemberData(nameof(Layouts))]
    public void HardDeletes_AreReclaimedOnce(bool forceMerge, bool useCompoundFile)
    {
        string path = NewPath($"hard-{forceMerge}-{useCompoundFile}");
        using (var writer = Open(path, useCompoundFile))
        {
            Fill(writer, 6);
            string before = Assert.Single(writer.CommittedSegments).SegmentId;
            writer.DeleteDocuments(new TermQuery("id", "2"));
            writer.DeleteDocuments(new TermQuery("id", "5"));

            Assert.Equal(1, Maintain(writer, forceMerge));

            var after = Assert.Single(writer.CommittedSegments);
            Assert.NotEqual(before, after.SegmentId);
            Assert.Equal(4, after.DocCount);
            Assert.Equal(4, after.LiveDocCount);
            Assert.Empty(Directory.GetFiles(path, before + "*"));

            Assert.Equal(0, Maintain(writer, forceMerge));
            Assert.Equal(after.SegmentId, Assert.Single(writer.CommittedSegments).SegmentId);
        }

        Assert.Equal([0, 1, 3, 4], LiveIds(path));
        var check = IndexValidator.Check(new MMapDirectory(path));
        Assert.True(check.IsHealthy, string.Join("; ", check.Issues));
    }

    [Theory(DisplayName = "Lone segment: Retained soft deletes cause no rewrite")]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedSoftDeletes_CauseNoRewrite(bool forceMerge)
    {
        using var writer = Open(NewPath($"soft-{forceMerge}"));
        Fill(writer, 4);
        string before = Assert.Single(writer.CommittedSegments).SegmentId;
        writer.SoftDeleteDocuments(new TermQuery("id", "1"));

        Assert.Equal(0, Maintain(writer, forceMerge));

        var after = Assert.Single(writer.CommittedSegments);
        Assert.Equal(before, after.SegmentId);
        Assert.Equal(3, after.LiveDocCount);
    }

    [Theory(DisplayName = "Lone segment: A hard delete is reclaimed and a retained soft delete is kept")]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDeletes_KeepTheRetainedOne(bool forceMerge)
    {
        using var writer = Open(NewPath($"mixed-{forceMerge}"));
        Fill(writer, 4);
        writer.SoftDeleteDocuments(new TermQuery("id", "1"));
        writer.DeleteDocuments(new TermQuery("id", "2"));

        Assert.Equal(1, Maintain(writer, forceMerge));
        Assert.Equal(0, Maintain(writer, forceMerge));

        var after = Assert.Single(writer.CommittedSegments);
        Assert.Equal(3, after.DocCount);
        Assert.Equal(2, after.LiveDocCount);
        Assert.NotNull(after.EarliestSoftDeleteTimestamp);
    }

    [Theory(DisplayName = "Lone segment: An expired soft delete is reclaimed")]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredSoftDelete_IsReclaimed(bool forceMerge)
    {
        string path = NewPath($"expired-{forceMerge}");
        using (var writer = Open(path))
        {
            Fill(writer, 4);
            writer.SoftDeleteDocuments(new TermQuery("id", "1"));
            writer.Commit();
        }
        SoftDeleteTiming.WaitForMillisecondRetention();

        using (var writer = Open(path, retentionSeconds: 0.001))
        {
            Assert.Equal(1, Maintain(writer, forceMerge));
            Assert.Equal(3, Assert.Single(writer.CommittedSegments).DocCount);
        }
        Assert.Equal([0, 2, 3], LiveIds(path));
    }

    [Theory(DisplayName = "Lone segment: A segment held by a snapshot is left alone")]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapshotHeldSegment_IsLeftAlone(bool forceMerge)
    {
        using var writer = Open(NewPath($"snapshot-{forceMerge}"));
        Fill(writer, 4);
        writer.DeleteDocuments(new TermQuery("id", "1"));
        writer.Commit();
        var snapshot = writer.CreateSnapshot();

        Assert.Equal(0, Maintain(writer, forceMerge));

        writer.ReleaseSnapshot(snapshot);
        Assert.Equal(1, Maintain(writer, forceMerge));
        Assert.Equal(3, Assert.Single(writer.CommittedSegments).DocCount);
    }

    [Theory(DisplayName = "Lone segment: A fully deleted segment is dropped, and the empty index reopens")]
    [InlineData(false)]
    [InlineData(true)]
    public void FullyDeletedSegment_IsDropped(bool forceMerge)
    {
        string path = NewPath($"empty-{forceMerge}");
        using (var writer = Open(path))
        {
            Fill(writer, 3);
            writer.DeleteDocuments(new MatchAllDocsQuery());
            Assert.Equal(1, Maintain(writer, forceMerge));
            Assert.Empty(writer.CommittedSegments);
            Assert.Equal(0, Maintain(writer, forceMerge));
        }
        Assert.Empty(LiveIds(path));
        Assert.Empty(Directory.GetFiles(path, "*.seg"));

        using (var writer = Open(path))
            Fill(writer, 2);
        Assert.Equal([0, 1], LiveIds(path));
        Assert.True(IndexValidator.Check(new MMapDirectory(path)).IsHealthy);
    }

    [Fact(DisplayName = "Lone segment: A higher limit leaves the segment alone")]
    public void HigherLimit_LeavesTheSegmentAlone()
    {
        using var writer = Open(NewPath("limit"));
        Fill(writer, 4);
        writer.DeleteDocuments(new TermQuery("id", "1"));

        Assert.Equal(0, writer.ForceMerge(2));
        Assert.Equal(4, Assert.Single(writer.CommittedSegments).DocCount);
    }

    private static int Maintain(IndexWriter writer, bool forceMerge) => forceMerge ? writer.ForceMerge(1) : writer.Compact();

    private string NewPath(string name)
    {
        string path = Path.Combine(_fixture.Path, $"lone-segment-{name}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static IndexWriter Open(string path, bool useCompoundFile = false, double retentionSeconds = 3600)
        => new(new MMapDirectory(path), new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            UseCompoundFile = useCompoundFile,
            SoftDeletesEnabled = true,
            SoftDeleteRetentionSeconds = retentionSeconds,
            DurableCommits = false,
        });

    private static void Fill(IndexWriter writer, int count)
    {
        for (int id = 0; id < count; id++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture)));
            writer.AddDocument(document);
        }
        writer.Commit();
    }

    private static int[] LiveIds(string path)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var hits = searcher.Search(new MatchAllDocsQuery(), 100, TestContext.Current.CancellationToken);
        return [.. hits.ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture)).Order()];
    }
}

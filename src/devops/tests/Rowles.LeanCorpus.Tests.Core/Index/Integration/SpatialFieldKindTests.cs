using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Segments may hold a spatial field of one name with different kinds, and such segments cannot be merged (ADR034).
/// Background merges must leave them apart, or the failed merge stops the writer.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class SpatialFieldKindTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly Dictionary<string, Func<string, IField>> s_kinds = new(StringComparer.Ordinal)
    {
        ["geo point"] = static name => new GeoPointField(name, 1, 2),
        ["xy point"] = static name => new XYPointField(name, 1, 2),
        ["xy shape"] = static name => new XYShapeField(name, new XYRectangle(0, 0, 1, 1)),
    };

    public static TheoryData<string, string> Pairs => new()
    {
        { "geo point", "xy point" }, { "xy point", "geo point" }, { "xy point", "xy shape" }, { "xy shape", "geo point" }
    };

    [Theory(DisplayName = "Spatial Kinds: One document of another kind does not stop the writer, and can be replaced")]
    [MemberData(nameof(Pairs))]
    public void OneOtherDocument_DoesNotStopTheWriter(string wrong, string right)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()) { AcceptsAnySpatialKindForTests = true })
        {
            Commit(writer, Document("wrong", s_kinds[wrong]("place")));
            for (int i = 0; i < 30; i++)
                Commit(writer, Document("right", s_kinds[right]("place")));

            using (var searcher = new IndexSearcher(directory))
            {
                Assert.Equal((1, 30), (Count(searcher, "wrong"), Count(searcher, "right")));
                Assert.InRange(searcher.GetSegmentReaders().Count, 2, 20);
            }

            // One segment is impossible while both kinds are live, and refusing changes nothing.
            Assert.ThrowsAny<Exception>(() => writer.ForceMerge(1));
            writer.UpdateDocument("id", "wrong", Document("wrong", s_kinds[right]("place")));
            writer.Commit();
            writer.ForceMerge(1);
        }

        using var repaired = new IndexSearcher(directory);
        Assert.Equal((1, 30), (Count(repaired, "wrong"), Count(repaired, "right")));
        var field = Assert.Single(Assert.Single(repaired.GetSegmentReaders()).Info.SpatialFields);
        Assert.Equal(right switch { "geo point" => SpatialFieldKind.GeoPoint, "xy point" => SpatialFieldKind.XYPoint, _ => SpatialFieldKind.XYShape }, field.Kind);
    }

    [Fact(DisplayName = "Spatial Kinds: Segments of each kind are merged with each other")]
    public void EachKind_IsMergedAlone()
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()) { AcceptsAnySpatialKindForTests = true })
        {
            string[] kinds = [.. s_kinds.Keys];
            for (int i = 0; i < 90; i++)
                Commit(writer, Document(kinds[i % 3], s_kinds[kinds[i % 3]]("place")));
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal([30, 30, 30], s_kinds.Keys.Select(kind => Count(searcher, kind)));
        Assert.InRange(searcher.GetSegmentReaders().Count, 3, 45);
        Assert.All(s_kinds.Keys, kind => Assert.Contains(searcher.GetSegmentReaders(), reader =>
            reader.MaxDoc > 1 && searcher.Search(new TermQuery("id", kind), 90, TestContext.Current.CancellationToken).ScoreDocs
                .Any(hit => hit.DocId >= reader.DocBase && hit.DocId < reader.DocBase + reader.MaxDoc)));
    }

    [Fact(DisplayName = "Spatial Kinds: Merge selection compares every field, and older Geo points by their coordinate fields")]
    public void Selection_ComparesEveryField()
    {
        SegmentInfo[] segments =
        [
            Segment("a", [("x", SpatialFieldKind.GeoPoint)]),
            Segment("b", [("y", SpatialFieldKind.XYPoint)]),
            Segment("c", [("x", SpatialFieldKind.GeoPoint), ("y", SpatialFieldKind.GeoPoint)]),
            Segment("d", []),
            Segment("e", [], "x_lat", "x_lon"),
            Segment("f", [("x", SpatialFieldKind.XYPoint)]),
            Segment("g", [("x", SpatialFieldKind.XYPoint)], live: 0),
            Segment("h", [], "y_lat", "y_lon"),
            Segment("i", [], "y_lat")
        ];
        var protectedSegments = new HashSet<string> { "d" };

        Assert.Equal(["a b e g i"], Offered(segments, protectedSegments, takes: 5));
        Assert.Equal(["a b e g i", "c h"], Offered(segments, protectedSegments, takes: 2, refuses: 5));
        Assert.Equal(["a b e g i", "c h", "f"], Offered(segments, protectedSegments, takes: 99));
        // Without a spatial field anywhere, coordinate names mean nothing.
        Assert.Equal(["d e h i"], Offered([.. segments.Where(static segment => segment.SpatialFields.Count == 0)], [], takes: 99));
    }

    private static List<string> Offered(SegmentInfo[] segments, HashSet<string> protectedSegments, int takes, int refuses = 0)
    {
        var policy = new RecordingPolicy(takes, refuses);
        MergePolicySelection.Find(policy, segments, protectedSegments, softDeleteRetentionSeconds: 0);
        return policy.Offered;
    }

    private static SegmentInfo Segment(string id, (string Name, SpatialFieldKind Kind)[] spatial, params string[] fields)
        => Segment(id, spatial, live: 1, fields);

    private static SegmentInfo Segment(string id, (string Name, SpatialFieldKind Kind)[] spatial, int live, params string[] fields) => new()
    {
        SegmentId = id,
        DocCount = 1,
        LiveDocCount = live,
        FieldNames = [.. fields],
        SpatialFields = [.. spatial.Select(static field => new SpatialFieldInfo { FieldName = field.Name, Kind = field.Kind })]
    };

    /// <summary>Notes the segments it may use, and selects them when there are enough and not a refused number.</summary>
    private sealed class RecordingPolicy(int takes, int refuses) : IMergePolicy
    {
        public List<string> Offered { get; } = [];

        public IReadOnlyList<SegmentInfo> FindMerges(IReadOnlyList<SegmentInfo> segments, IReadOnlySet<string> protectedSegmentIds)
        {
            var allowed = segments.Where(segment => !protectedSegmentIds.Contains(segment.SegmentId)).ToList();
            Offered.Add(string.Join(' ', allowed.Select(static segment => segment.SegmentId).Order(StringComparer.Ordinal)));
            return allowed.Count >= takes && allowed.Count != refuses ? allowed : [];
        }
    }

    private static void Commit(IndexWriter writer, LeanDocument document)
    {
        writer.AddDocument(document);
        writer.Commit();
        writer.MergeTask?.Wait(TestContext.Current.CancellationToken);
    }

    private static LeanDocument Document(string id, IField field)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(field);
        return document;
    }

    private static int Count(IndexSearcher searcher, string id)
        => searcher.Search(new TermQuery("id", id), 1, TestContext.Current.CancellationToken).TotalHits;

    private MMapDirectory NewDirectory()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }
}

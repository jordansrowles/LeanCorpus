using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>A document that cannot be indexed is refused before any buffer changes, so nothing else is lost.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class RejectedDocumentTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly Dictionary<string, Func<float, IField>> s_fields = new(StringComparer.Ordinal)
    {
        ["text"] = static boost => new TextField("field", "word", stored: false, boost),
        ["string"] = static boost => new StringField("field", "word", stored: false, boost),
        ["number"] = static boost => new NumericField("field", 1, stored: false, boost),
        ["long"] = static boost => new Int64Field("field", 1, stored: false, boost),
        ["vector"] = static boost => new VectorField("field", new float[] { 1, 2 }, boost),
        ["geo point"] = static boost => new GeoPointField("field", 1, 2, boost),
        ["xy point"] = static boost => new XYPointField("field", 1, 2, boost),
        ["geo shape"] = static boost => new LatLonShapeField("field", new GeoRectangle(0, 0, 1, 1), boost),
        ["xy shape"] = static boost => new XYShapeField("field", new XYRectangle(0, 0, 1, 1), boost),
    };

    public static TheoryData<string> Kinds => [.. s_fields.Keys];
    public static TheoryData<string> Ways => ["add", "add many", "block", "update", "update many"];

    [Theory(DisplayName = "Rejected Documents: Two boosts for one field are refused and other documents are kept")]
    [MemberData(nameof(Kinds))]
    public void ConflictingBoosts_AreRefused(string kind)
    {
        Func<float, IField> field = s_fields[kind];
        Check(writer => writer.AddDocument(Document("bad", field(2f), new StringField("other", "x"), field(3f))));
    }

    [Theory(DisplayName = "Rejected Documents: Every way to add a document refuses it before anything changes")]
    [MemberData(nameof(Ways))]
    public void EveryWay_RefusesFirst(string way)
    {
        LeanDocument bad = Document("bad", s_fields["text"](2f), s_fields["text"](3f));
        Check(way switch
        {
            "add many" => writer => writer.AddDocuments([bad, Document("bad")]),
            "block" => writer => writer.AddDocumentBlock([Document("bad"), bad]),
            "update" => writer => writer.UpdateDocument("id", "good", bad),
            "update many" => writer => writer.UpdateDocuments("id", [("other", Document("bad")), ("good", bad)]),
            _ => writer => writer.AddDocument(bad)
        });
    }

    [Theory(DisplayName = "Rejected Documents: Equal boosts, or one boost beside the default, are accepted for every field type")]
    [MemberData(nameof(Kinds))]
    public void AgreeingBoosts_AreKept(string kind)
    {
        Func<float, IField> field = s_fields[kind];
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Document("plain", field(1f)));
            writer.AddDocument(Document("same", field(2f), field(2f)));
            writer.AddDocument(Document("default first", field(1f), field(3f)));
            writer.AddDocument(Document("default last", field(4f), field(1f)));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.True(reader.TryGetFieldBoosts("field", out var boosts));
        Assert.Equal([1f, 2f, 3f, 4f], boosts);
    }

    private void Check(Action<IndexWriter> add)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Document("good"));
            var error = Assert.Throws<InvalidOperationException>(() => add(writer));
            Assert.Contains("conflicting boosts (2 and 3)", error.Message, StringComparison.Ordinal);
            writer.AddDocument(Document("good"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((2, 0), (Count(searcher, "good"), Count(searcher, "bad")));
    }

    private static LeanDocument Document(string id, params IField[] fields)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        foreach (IField field in fields)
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

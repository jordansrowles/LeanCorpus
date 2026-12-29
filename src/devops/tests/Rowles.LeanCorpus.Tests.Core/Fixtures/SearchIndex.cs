using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Fixtures;

/// <summary>An index of a few documents with a searcher over it, for tests of what a query finds.</summary>
internal sealed class SearchIndex : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "search-index-");

    private SearchIndex(IEnumerable<IEnumerable<LeanDocument>> segments, IndexSearcherConfig? searcherConfig)
    {
        Directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(Directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
        {
            foreach (var segment in segments)
            {
                foreach (var document in segment)
                    writer.AddDocument(document);
                writer.Commit();
            }
        }

        Searcher = new IndexSearcher(Directory, searcherConfig ?? new IndexSearcherConfig());
    }

    public MMapDirectory Directory { get; }

    public IndexSearcher Searcher { get; }

    /// <summary>One document for each text, in the field <c>body</c>. The number of a text is its document.</summary>
    public static SearchIndex OfTexts(params string[] bodies)
        => Of([.. bodies.Select(static body => Document(new TextField("body", body)))]);

    /// <summary>One document for each value, which is not split into words.</summary>
    public static SearchIndex OfValues(string field, params string[] values)
        => Of([.. values.Select(value => Document(new StringField(field, value)))]);

    public static SearchIndex Of(params LeanDocument[] documents) => new([documents], null);

    /// <summary>One segment for each group of texts.</summary>
    public static SearchIndex OfSegments(IndexSearcherConfig? searcherConfig, params string[][] segments)
        => new(segments.Select(static bodies => bodies.Select(static body => Document(new TextField("body", body)))), searcherConfig);

    public static LeanDocument Document(params IField[] fields)
    {
        var document = new LeanDocument();
        foreach (var field in fields)
            document.Add(field);
        return document;
    }

    /// <summary>The query finds exactly these documents.</summary>
    public void AssertFinds(Query query, params int[] expected) => Searcher.AssertFinds(query, expected);

    /// <summary>The query gives a document this score.</summary>
    public float Score(Query query, int document)
        => Assert.Single(Search(query).ScoreDocs, hit => hit.DocId == document).Score;

    public TopDocs Search(Query query, int topN = 1_000) => Searcher.Search(query, topN, TestContext.Current.CancellationToken);

    public void Dispose()
    {
        Searcher.Dispose();
        Directory.Dispose();
        TestDirectoryFixture.TryDeleteDirectory(_path);
    }
}

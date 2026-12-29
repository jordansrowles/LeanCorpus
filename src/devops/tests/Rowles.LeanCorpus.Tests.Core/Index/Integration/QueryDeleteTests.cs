using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>What deleting by query selects, and how much of the index it reads to do so.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class QueryDeleteTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] Towns = ["Leeds", "Lincoln", "York", "Bath", "Truro", "Whitby", "Ely"];

    public static TheoryData<string> Queries => ["term", "prefix", "wildcard", "range", "boolean", "phrase", "numeric", "all"];

    [Theory(DisplayName = "Query deletes: every document that a search finds is deleted, and no other")]
    [MemberData(nameof(Queries))]
    public void Delete_RemovesWhatSearchFinds(string kind)
    {
        using var directory = new MMapDirectory(Path.Combine(fixture.Path, kind));
        using var writer = Write(directory, documents: 3_000, perSegment: 700);
        Query query = CreateQuery(kind);
        HashSet<string> found = Find(directory, query);
        HashSet<string> all = Find(directory, new MatchAllDocsQuery());
        Assert.NotEmpty(found);

        writer.DeleteDocuments(query);
        writer.Commit();

        Assert.Equal(all.Except(found).Order(), Find(directory, new MatchAllDocsQuery()).Order());
    }

    [Theory(DisplayName = "Query deletes: more deletes do not open the segments more often")]
    [InlineData(false)]
    [InlineData(true)]
    public void MoreDeletes_OpenSegmentsNoMoreOften(bool compound)
    {
        // More segments than a searcher keeps open by default.
        using var directory = new MMapDirectory(Path.Combine(fixture.Path, $"opens-{compound}"));
        using var writer = Write(directory, documents: 270, perSegment: 1, compound);

        int one = CountOpens(deletes: 1);
        int twenty = CountOpens(deletes: 20);

        Assert.InRange(twenty, 1, one);

        int CountOpens(int deletes)
        {
            for (int i = 0; i < deletes; i++)
                writer.DeleteDocuments(new PrefixQuery("id", $"nobody-{i}"));
            using var counter = new OpenCounter(directory.DirectoryPath, compound ? ".cfs" : ".dic");
            _ = writer.GetNrtSegments();
            return counter.Count;
        }
    }

    private static Query CreateQuery(string kind) => kind switch
    {
        "term" => new TermQuery("town", "Leeds"),
        "prefix" => new PrefixQuery("town", "L"),
        "wildcard" => new WildcardQuery("town", "*th*"),
        "range" => new TermRangeQuery("town", "Leeds", "Truro"),
        "boolean" => new BooleanQuery.Builder()
            .Add(new TermQuery("body", "market"), Occur.Must)
            .Add(new TermQuery("town", "York"), Occur.MustNot)
            .Build(),
        "phrase" => new PhraseQuery("body", "old", "market"),
        "numeric" => new RangeQuery("number", 500, 2_100),
        "all" => new MatchAllDocsQuery(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static HashSet<string> Find(MMapDirectory directory, Query query)
    {
        using var searcher = new IndexSearcher(directory);
        ScoreDoc[] hits = searcher.Search(query, int.MaxValue).ScoreDocs;
        var found = hits.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).ToHashSet();
        Assert.Equal(hits.Length, found.Count);
        return found;
    }

    private static IndexWriter Write(MMapDirectory directory, int documents, int perSegment, bool compound = false)
    {
        var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DurableCommits = false,
            MaxBufferedDocs = perSegment,
            UseCompoundFile = compound,
            MergePolicy = NoMergePolicy.Instance,
        });
        for (int i = 0; i < documents; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"{i}", stored: true));
            document.Add(new StringField("town", Towns[i % Towns.Length]));
            document.Add(new TextField("body", i % 3 == 0 ? "the old market square" : i % 3 == 1 ? "market in an old town" : "a quiet harbour"));
            document.Add(new Int64Field("number", i));
            writer.AddDocument(document);
        }

        writer.Commit();
        return writer;
    }

    private sealed class OpenCounter : IFileOperationObserver, IDisposable
    {
        private readonly IDisposable _registration;
        private readonly string _extension;
        private int _count;

        internal OpenCounter(string path, string extension)
        {
            _extension = extension;
            _registration = FileOperationInterception.Register(path, this);
        }

        internal int Count => _count;

        public void Before(FileOperation operation, string path)
        {
            if (operation == FileOperation.Open && path.EndsWith(_extension, StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
        }

        public void Completed(FileOperation operation, string path, string? source = null) { }
        public void ReportFailure(Exception exception) { }
        public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries) => entries;
        public Stream Wrap(string path, FileStream stream) => stream;
        public void Dispose() => _registration.Dispose();
    }
}

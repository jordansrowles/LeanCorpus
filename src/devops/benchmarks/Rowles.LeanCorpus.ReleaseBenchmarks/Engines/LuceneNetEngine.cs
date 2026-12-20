using System.Reflection;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Search.Highlight;
using Lucene.Net.Store;
using Lucene.Net.Util;
using LuceneDocument = Lucene.Net.Documents.Document;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

/// <summary>Lucene.NET 4.8 with default configuration: the reference line and the host-drift control.</summary>
public sealed class LuceneNetEngine : IReleaseEngine
{
    private const LuceneVersion Version = LuceneVersion.LUCENE_48;
    private readonly StandardAnalyzer analyser = new(Version);

    public string InformationalVersion =>
        typeof(IndexWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public bool SupportsForceMerge => true;

    public IReleaseWriter OpenWriter(string path) => new Writer(path);

    public IReleaseReader OpenReader(string path) => new Reader(path);

    public int CountSegments(string path)
    {
        using var directory = new MMapDirectory(new DirectoryInfo(path));
        using var reader = DirectoryReader.Open(directory);
        return reader.Leaves.Count;
    }

    public long Analyse(string text)
    {
        long count = 0;
        using var stream = analyser.GetTokenStream("body", text);
        stream.Reset();
        while (stream.IncrementToken())
            count++;
        stream.End();
        return count;
    }

    public IReadOnlyList<string> Tokens(string text)
    {
        var tokens = new List<string>();
        using var stream = analyser.GetTokenStream("body", text);
        var term = stream.GetAttribute<ICharTermAttribute>();
        stream.Reset();
        while (stream.IncrementToken())
            tokens.Add(term.ToString()!);
        stream.End();
        return tokens;
    }

    private sealed class Writer : IReleaseWriter
    {
        private readonly MMapDirectory directory;
        private readonly StandardAnalyzer analyser = new(Version);
        private readonly IndexWriter writer;

        public Writer(string path)
        {
            directory = new MMapDirectory(new DirectoryInfo(path));
            writer = new IndexWriter(directory, new IndexWriterConfig(Version, analyser));
        }

        public void Add(ReleaseRecord record) => writer.AddDocument(ToDocument(record));

        public void Update(ReleaseRecord record) => writer.UpdateDocument(new Term("id", record.Id), ToDocument(record));

        public void Delete(string id) => writer.DeleteDocuments(new Term("id", id));

        public void ForceMerge() => writer.ForceMerge(1);

        public void Commit() => writer.Commit();

        public void Dispose()
        {
            writer.Dispose();
            analyser.Dispose();
            directory.Dispose();
        }

        private static LuceneDocument ToDocument(ReleaseRecord record) =>
        [
            new StringField("id", record.Id, Field.Store.YES),
            new TextField("title", record.Title, Field.Store.YES),
            new DoubleField("timestamp", record.Timestamp, Field.Store.YES),
            new DoubleDocValuesField("timestamp", record.Timestamp),
            new TextField("body", record.Text, Field.Store.YES)
        ];
    }

    private sealed class Reader : IReleaseReader
    {
        private const int TopN = 10;
        private static readonly Sort NewestFirst = new(new SortField("timestamp", SortFieldType.DOUBLE, reverse: true));
        private readonly MMapDirectory directory;
        private readonly DirectoryReader reader;
        private readonly IndexSearcher searcher;
        private readonly StandardAnalyzer analyser = new(Version);
        private TopDocs? last;

        public Reader(string path)
        {
            directory = new MMapDirectory(new DirectoryInfo(path));
            reader = DirectoryReader.Open(directory);
            searcher = new IndexSearcher(reader);
        }

        public int Term(string term) => Search(BodyTerm(term));

        public int And(TermPair pair) => Search(Combine(pair, Occur.MUST));

        public int Or(TermPair pair) => Search(Combine(pair, Occur.SHOULD));

        public int Phrase(IReadOnlyList<string> words)
        {
            var query = new PhraseQuery();
            foreach (var word in words)
                query.Add(new Term("body", word));
            return Search(query);
        }

        public int Prefix(string prefix) => Search(new PrefixQuery(new Term("body", prefix)));

        public int Wildcard(string pattern) => Search(new WildcardQuery(new Term("body", pattern)));

        public int Fuzzy(string term) => Search(new FuzzyQuery(new Term("body", term)));

        public int Range(TimestampWindow window) => Search(ToRange(window));

        public int TermInRange(string term, TimestampWindow window) =>
            Search(new BooleanQuery { { BodyTerm(term), Occur.MUST }, { ToRange(window), Occur.MUST } });

        public int TermSortedByTimestamp(string term)
        {
            last = searcher.Search(BodyTerm(term), TopN, NewestFirst);
            return last.ScoreDocs.Length;
        }

        public int Highlight(TermPair pair)
        {
            var query = Combine(pair, Occur.MUST);
            var hits = Search(query);
            var highlighter = new Highlighter(new QueryScorer(query));
            var characters = 0;
            foreach (var hit in last!.ScoreDocs)
                characters += highlighter.GetBestFragment(analyser, "body", searcher.Doc(hit.Doc).Get("body"))?.Length ?? 0;
            return characters == 0 ? 0 : hits;
        }

        public string? Lookup(string id)
        {
            last = searcher.Search(new TermQuery(new Term("id", id)), 1);
            return last.ScoreDocs.Length == 0 ? null : searcher.Doc(last.ScoreDocs[0].Doc).Get("title");
        }

        public bool HasStoredFields(ReleaseRecord record)
        {
            var hits = searcher.Search(new TermQuery(new Term("id", record.Id)), 2).ScoreDocs;
            if (hits.Length != 1)
                return false;
            var document = searcher.Doc(hits[0].Doc);
            return document.Get("id") == record.Id && document.Get("title") == record.Title && document.Get("body") == record.Text &&
                document.GetField("timestamp")?.GetDoubleValue() == record.Timestamp;
        }

        public IReadOnlyList<string> LastHitIds() =>
            last is null ? [] : [.. last.ScoreDocs.Select(hit => searcher.Doc(hit.Doc).Get("id"))];

        public void Dispose()
        {
            reader.Dispose();
            analyser.Dispose();
            directory.Dispose();
        }

        private int Search(Query query)
        {
            last = searcher.Search(query, TopN);
            return last.ScoreDocs.Length;
        }

        private static TermQuery BodyTerm(string term) => new(new Term("body", term));

        private static Query ToRange(TimestampWindow window) =>
            NumericRangeQuery.NewDoubleRange("timestamp", window.Minimum, window.Maximum, minInclusive: true, maxInclusive: true);

        private static BooleanQuery Combine(TermPair pair, Occur occur) =>
            new() { { BodyTerm(pair.First), occur }, { BodyTerm(pair.Second), occur } };
    }
}

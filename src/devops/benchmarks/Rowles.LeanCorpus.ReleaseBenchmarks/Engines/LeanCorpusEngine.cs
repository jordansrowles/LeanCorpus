using System.Globalization;
using System.Reflection;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

/// <summary>
/// LeanCorpus from NuGet with default configuration. <c>LEANCORPUS_1X</c> covers the only two public API
/// differences between 1.3.0 and the current release: no force merge, and an analyser that returns a list.
/// </summary>
public sealed class LeanCorpusEngine : IReleaseEngine
{
    private readonly StandardAnalyser analyser = new();
#if !LEANCORPUS_1X
    private readonly CountingSink counter = new();
#endif

    public string InformationalVersion =>
        typeof(IndexWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

#if LEANCORPUS_1X
    public bool SupportsForceMerge => false;
#else
    public bool SupportsForceMerge => true;
#endif

    public IReleaseWriter OpenWriter(string path) => new Writer(path);

    public IReleaseReader OpenReader(string path) => new Reader(path);

    public int CountSegments(string path) => Directory.GetFiles(path, "*.seg").Length;

#if LEANCORPUS_1X
    public long Analyse(string text) => analyser.Analyse(text).Count;

    public IReadOnlyList<string> Tokens(string text) => [.. analyser.Analyse(text).Select(static token => token.Text)];
#else
    public long Analyse(string text)
    {
        counter.Count = 0;
        analyser.Analyse(text, counter);
        return counter.Count;
    }

    public IReadOnlyList<string> Tokens(string text)
    {
        var sink = new TextSink();
        analyser.Analyse(text, sink);
        return sink.Tokens;
    }

    private sealed class CountingSink : ISpanTokenSink
    {
        public long Count;

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload) => Count++;
    }

    private sealed class TextSink : ISpanTokenSink
    {
        public List<string> Tokens { get; } = [];

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, byte[]? payload) =>
            Tokens.Add(text.ToString());
    }
#endif

    private sealed class Writer : IReleaseWriter
    {
        private readonly MMapDirectory directory;
        private readonly IndexWriter writer;

        public Writer(string path)
        {
            directory = new MMapDirectory(path);
            writer = new IndexWriter(directory, new IndexWriterConfig());
        }

        public void Add(ReleaseRecord record) => writer.AddDocument(ToDocument(record));

        public void Update(ReleaseRecord record) => writer.UpdateDocument("id", record.Id, ToDocument(record));

        public void Delete(string id) => writer.DeleteDocuments(new TermQuery("id", id));

#if LEANCORPUS_1X
        public void ForceMerge() => throw new NotSupportedException("LeanCorpus 1.x has no force merge.");
#else
        public void ForceMerge() => writer.ForceMerge(1);
#endif

        public void Commit() => writer.Commit();

        public void Dispose()
        {
            writer.Dispose();
            directory.Dispose();
        }

        private static LeanDocument ToDocument(ReleaseRecord record)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", record.Id, stored: true));
            document.Add(new TextField("title", record.Title, stored: true));
            document.Add(new NumericField("timestamp", record.Timestamp, stored: true));
            document.Add(new TextField("body", record.Text, stored: true));
            return document;
        }
    }

    private sealed class Reader : IReleaseReader
    {
        private const int TopN = 10;
        private readonly MMapDirectory directory;
        private readonly IndexSearcher searcher;
        private readonly Highlighter highlighter = new();
        private TopDocs? last;

        public Reader(string path)
        {
            directory = new MMapDirectory(path);
            searcher = new IndexSearcher(directory, new IndexSearcherConfig());
        }

        public int Term(string term) => Search(new TermQuery("body", term));

        public int And(TermPair pair) => Search(Combine(pair, Occur.Must));

        public int Or(TermPair pair) => Search(Combine(pair, Occur.Should));

        public int Phrase(IReadOnlyList<string> words) => Search(new PhraseQuery("body", [.. words]));

        public int Prefix(string prefix) => Search(new PrefixQuery("body", prefix));

        public int Wildcard(string pattern) => Search(new WildcardQuery("body", pattern));

        public int Fuzzy(string term) => Search(new FuzzyQuery("body", term, 2));

        public int Range(TimestampWindow window) => Search(new RangeQuery("timestamp", window.Minimum, window.Maximum));

        public int TermInRange(string term, TimestampWindow window) => Search(new BooleanQuery.Builder()
            .Add(new TermQuery("body", term), Occur.Must)
            .Add(new RangeQuery("timestamp", window.Minimum, window.Maximum), Occur.Must)
            .Build());

        public int TermSortedByTimestamp(string term)
        {
            last = searcher.Search(new TermQuery("body", term), TopN, new SortField(SortFieldType.Numeric, "timestamp", descending: true));
            return last.ScoreDocs.Length;
        }

        public int Highlight(TermPair pair)
        {
            var hits = And(pair);
            var terms = new HashSet<string>(StringComparer.Ordinal) { pair.First, pair.Second };
            var characters = 0;
            foreach (var hit in last!.ScoreDocs)
                characters += highlighter.GetBestFragment(searcher.GetStoredFields(hit.DocId)["body"][0], terms).Length;
            return characters == 0 ? 0 : hits;
        }

        public string? Lookup(string id)
        {
            last = searcher.Search(new TermQuery("id", id), 1);
            return last.ScoreDocs.Length == 0 ? null : searcher.GetStoredFields(last.ScoreDocs[0].DocId)["title"][0];
        }

        public bool HasStoredFields(ReleaseRecord record)
        {
            var hits = searcher.Search(new TermQuery("id", record.Id), 2).ScoreDocs;
            if (hits.Length != 1)
                return false;
            var fields = searcher.GetStoredFields(hits[0].DocId);
            return Matches("id", record.Id) && Matches("title", record.Title) && Matches("body", record.Text) &&
                fields.TryGetValue("timestamp", out var timestamps) &&
                double.Parse(timestamps[0], CultureInfo.InvariantCulture).Equals(record.Timestamp);

            bool Matches(string name, string expected) =>
                fields.TryGetValue(name, out var values) && values.Count == 1 && values[0] == expected;
        }

        public IReadOnlyList<string> LastHitIds() =>
            last is null ? [] : [.. last.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])];

        public void Dispose()
        {
            searcher.Dispose();
            directory.Dispose();
        }

        private int Search(Query query)
        {
            last = searcher.Search(query, TopN);
            return last.ScoreDocs.Length;
        }

        private static BooleanQuery Combine(TermPair pair, Occur occur) => new BooleanQuery.Builder()
            .Add(new TermQuery("body", pair.First), occur)
            .Add(new TermQuery("body", pair.Second), occur)
            .Build();
    }
}

using System.Globalization;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Checks Boolean queries that hold number ranges against a model of the documents, because a range beside other
/// clauses is answered from the number column where that is possible and from the points where it is not.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class BooleanRangeClauseTests : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 400;
    private static readonly string[] Words = ["leeds", "york", "hull", "bath", "ely"];

    // Every way a number can be indexed that decides whether its column can stand in for its points.
    private static readonly string[] DoubleFields = ["price", "sparse", "repeated", "partlyHidden", "hidden", "rated", "place_lat", "constant"];
    private static readonly string[] IntegerFields = ["date", "repeatedDate", "partlyHiddenDate", "hiddenDate"];

    private readonly TestDirectoryFixture _fixture;

    public BooleanRangeClauseTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Boolean Range Clauses: Match A Model Of The Documents")]
    [InlineData(1, false, false)]
    [InlineData(2, false, true)]
    [InlineData(3, true, false)]
    public void RandomQueries_MatchTheModel(int seed, bool merged, bool blockMaxWand)
    {
        var random = new Random(seed); // NOSONAR: S2245, a repeatable test sequence, not a secret.
        using var directory = new MMapDirectory(NewFolder());
        Model model = Write(directory, random, merged);
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = false, EnableBlockMaxWand = blockMaxWand });
        model.ReadPositions(searcher);

        int withResults = 0;
        for (int i = 0; i < 200; i++)
        {
            Query query = i % 2 == 0 ? RandomFilteredText(random) : RandomBoolean(random, depth: 0);
            Dictionary<int, double> expected = model.Evaluate(query, searcher);
            AssertSame(expected, searcher.Search(query, DocumentCount), query);
            Assert.Equal(expected.Count, searcher.Count(query));

            // A short page must hold the best of all matches, not of the first ones found.
            TopDocs page = searcher.Search(query, 5);
            Assert.Equal(expected.Count, page.TotalHits);
            double[] best = [.. expected.Values.OrderDescending().Take(5)];
            Assert.Equal(best.Length, page.ScoreDocs.Length);
            for (int rank = 0; rank < best.Length; rank++)
                AssertClose(best[rank], page.ScoreDocs[rank].Score, query);
            if (expected.Count > 0)
                withResults++;
        }

        // Otherwise the comparison would mostly be of nothing with nothing.
        Assert.True(withResults > 100, $"Only {withResults} queries found anything.");
    }

    [Theory(DisplayName = "Boolean Range Clauses: Doc Values Only On An Earlier Number")]
    [InlineData(false)]
    [InlineData(true)]
    public void EarlierNumberWithDocValues_DoesNotHideTheLater(bool writtenBeforeRepeatedNumbers)
    {
        string path = NewFolder();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "york"));
            // A point always writes its coordinates with doc values, and a number without a declared use never does.
            document.Add(new GeoPointField("place", 10, 0));
            document.Add(new NumericField("place_lat", 50));
            writer.AddDocument(document);
            writer.Commit();
        }
        if (writtenBeforeRepeatedNumbers)
        {
            OldIndexFormat.RemoveFileRecords(path);
            BKDWriter.Write(Assert.Single(Directory.GetFiles(path, "*.bkd")), new() { ["place_lat"] = [(50, 0)], ["place_lon"] = [(0, 0)] });
        }

        using var reopened = new MMapDirectory(path);
        using var searcher = new IndexSearcher(reopened);
        Assert.Equal(1, searcher.Count(new RangeQuery("place_lat", 49, 51)));
        Assert.Equal(1, searcher.Count(WordIn("york", "place_lat", 49, 51)));
        Assert.Equal(searcher.Count(new RangeQuery("place_lat", 9, 11)), searcher.Count(WordIn("york", "place_lat", 9, 11)));
    }

    [Fact(DisplayName = "Boolean Range Clauses: A Word With A Wide Range Does Not Collect The Range")]
    public void WordWithWideRange_AllocatesLittle()
    {
        const int documents = 20_000;
        using var directory = new MMapDirectory(NewFolder());
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = documents, Schema = FieldUsageSchemas.SortAndFacet }))
        {
            for (int i = 0; i < documents; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", i % 100 == 0 ? "york" : "leeds", stored: false));
                document.Add(new Int64Field("date", i, stored: false));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = false, MaxConcurrency = 1 });
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "york"), Occur.Must)
            .Add(new Int64RangeQuery("date", 100, documents), Occur.Must)
            .Build();
        for (int i = 0; i < 3; i++)
            Assert.Equal(199, searcher.Search(query, 10).TotalHits);

        long before = GC.GetAllocatedBytesForCurrentThread();
        searcher.Search(query, 10);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // A list of the range's documents alone takes 159 KB.
        Assert.InRange(allocated, 0, 40_000);
    }

    private static BooleanQuery WordIn(string word, string field, double min, double max)
        => new BooleanQuery.Builder()
            .Add(new TermQuery("body", word), Occur.Must)
            .Add(new RangeQuery(field, min, max), Occur.Must)
            .Build();

    private string NewFolder()
    {
        string path = Path.Combine(_fixture.Path, "boolean_range_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static Model Write(MMapDirectory directory, Random random, bool merged)
    {
        var model = new Model();
        // An index can be written with another schema later, so some segments have no column for the partly hidden numbers.
        IndexWriter OpenWriter(FieldUsage partlyHidden) => new(directory, new IndexWriterConfig
        {
            MaxBufferedDocs = 60,
            MergePolicy = NoMergePolicy.Instance,
            // Small leaves, so that narrow ranges are known to be narrow.
            BKDMaxLeafSize = 4,
            Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet }
                .Add(new FieldMapping("hidden", FieldType.Numeric))
                .Add(new FieldMapping("hiddenDate", FieldType.Int64))
                .Add(new FieldMapping("partlyHidden", FieldType.Numeric) { Usage = partlyHidden })
                .Add(new FieldMapping("partlyHiddenDate", FieldType.Int64) { Usage = partlyHidden })
        });
        var writer = OpenWriter(FieldUsage.Sort);
        using var last = new Closer(() => writer.Dispose());
        for (int id = 0; id < DocumentCount; id++)
        {
            if (id > 0 && id % 100 == 0)
            {
                writer.Commit();
                writer.Dispose();
                writer = OpenWriter(id % 200 == 0 ? FieldUsage.Sort : FieldUsage.None);
            }

            var numbers = new Dictionary<string, double[]>();
            var integers = new Dictionary<string, long[]>();
            var document = new LeanDocument();
            document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
            document.Add(new TextField("body", string.Join(' ', Enumerable.Range(0, random.Next(1, 6)).Select(_ => Words[Math.Min(random.Next(Words.Length), random.Next(Words.Length))]))));

            void Double(string field, double value, float boost = 1f)
            {
                document.Add(new NumericField(field, value, stored: false, boost));
                numbers[field] = numbers.TryGetValue(field, out var earlier) ? [.. earlier, value] : [value];
            }
            void Integer(string field, long value)
            {
                document.Add(new Int64Field(field, value, stored: false));
                integers[field] = integers.TryGetValue(field, out var earlier) ? [.. earlier, value] : [value];
            }
            double Next() => random.Next(12) switch
            {
                0 => double.NaN,
                1 => double.PositiveInfinity,
                2 => -0.0,
                3 => random.NextDouble() * 100,
                _ => random.Next(-10, 100)
            };

            Double("price", Next());
            if (random.Next(3) == 0) Double("sparse", Next());
            for (int i = random.Next(3); i >= 0; i--) Double("repeated", Next());
            Double("partlyHidden", Next());
            Double("hidden", Next());
            float rating = random.Next(2) == 0 ? 1f : 2.5f;
            Double("rated", Next(), boost: rating);
            Double("place_lat", random.Next(-90, 90));
            Double("constant", 7);
            Integer("date", random.Next(-10, 100));
            for (int i = random.Next(3); i >= 0; i--) Integer("repeatedDate", random.Next(-10, 100));
            Integer("partlyHiddenDate", random.Next(-10, 100));
            Integer("hiddenDate", random.Next(2) == 0 ? long.MinValue : long.MaxValue);

            writer.AddDocument(document);
            model.Documents.Add(new ModelDocument(numbers, integers, rating));
        }
        writer.Commit();

        for (int id = 3; id < DocumentCount; id += 17)
        {
            writer.DeleteDocuments(new TermQuery("id", id.ToString(CultureInfo.InvariantCulture)));
            model.Documents[id] = null;
        }
        writer.Commit();
        if (merged)
        {
            writer.ForceMerge(1);
            writer.Commit();
        }
        return model;
    }

    private sealed class Closer(Action close) : IDisposable
    {
        public void Dispose() => close();
    }

    /// <summary>Builds what applications send most: some text with one or more filters.</summary>
    private static BooleanQuery RandomFilteredText(Random random)
    {
        var words = new BooleanQuery.Builder().WithBoost(random.Next(2) == 0 ? 1f : 3f);
        for (int i = random.Next(1, 4); i > 0; i--)
            words.Add(new TermQuery("body", Words[random.Next(Words.Length)]), random.Next(4) == 0 ? Occur.Must : Occur.Should);
        Query text = random.Next(4) switch
        {
            0 => new PrefixQuery("body", "y"),
            1 => new MatchAllDocsQuery(),
            _ => words.Build()
        };

        var builder = new BooleanQuery.Builder().Add(text, Occur.Must);
        for (int i = random.Next(1, 4); i > 0; i--)
            builder.Add(RandomRange(random), random.Next(5) == 0 ? Occur.MustNot : Occur.Must);
        return builder.Build();
    }

    private static BooleanQuery RandomBoolean(Random random, int depth)
    {
        var builder = new BooleanQuery.Builder();
        int clauses = random.Next(2, 5);
        int optional = 0;
        // Alone, prohibited clauses match nothing.
        for (int i = 0; i < clauses; i++)
        {
            Occur occur = random.Next(i == 0 ? 7 : 10) switch { < 5 => Occur.Must, < 7 => Occur.Should, _ => Occur.MustNot };
            if (occur == Occur.Should)
                optional++;
            Query clause = random.Next(10) switch
            {
                < 5 => RandomRange(random),
                < 8 => new TermQuery("body", Words[random.Next(Words.Length)]),
                8 when depth < 2 => RandomBoolean(random, depth + 1),
                _ => new PrefixQuery("body", "y")
            };
            if (random.Next(4) == 0)
                clause.Boost = 1.5f;
            builder.Add(clause, occur);
        }
        if (optional > 0 && random.Next(4) == 0)
            builder.SetMinimumNumberShouldMatch(random.Next(1, optional + 1));
        if (random.Next(4) == 0)
            builder.WithBoost(2f);
        return builder.Build();
    }

    private static Query RandomRange(Random random)
    {
        int low = random.Next(-15, 60), high = low + random.Next(-2, 80);
        bool includeLow = random.Next(3) != 0, includeHigh = random.Next(3) != 0;
        if (random.Next(3) == 0)
        {
            return new Int64RangeQuery(IntegerFields[random.Next(IntegerFields.Length)], random.Next(6) == 0 ? long.MinValue : low, high, includeLow, includeHigh);
        }
        return new RangeQuery(DoubleFields[random.Next(DoubleFields.Length)], low,
            random.Next(6) == 0 ? double.PositiveInfinity : high, includeLow, includeHigh);
    }

    private static void AssertSame(Dictionary<int, double> expected, TopDocs actual, Query query)
    {
        Assert.True(expected.Count == actual.TotalHits, $"Expected {expected.Count} matches, found {actual.TotalHits}: {Describe(query)}");
        Assert.Equal(expected.Count, actual.ScoreDocs.Length);
        foreach (ScoreDoc found in actual.ScoreDocs)
        {
            Assert.True(expected.TryGetValue(found.DocId, out double score), $"Document {found.DocId} should not match: {Describe(query)}");
            AssertClose(score, found.Score, query);
        }
    }

    private static void AssertClose(double expected, double actual, Query query)
        => Assert.True(Math.Abs(expected - actual) <= 1e-5 * Math.Max(1, expected), $"Expected score {expected}, found {actual}: {Describe(query)}");

    private static string Describe(Query query) => query switch
    {
        BooleanQuery boolean => $"({string.Join(' ', boolean.Clauses.Select(clause => $"{clause.Occur}:{Describe(clause.Query)}"))})~{boolean.MinimumNumberShouldMatch}^{boolean.Boost}",
        RangeQuery range => $"{range.Field}{(range.IncludeMin ? '[' : '{')}{range.Min} {range.Max}{(range.IncludeMax ? ']' : '}')}^{range.Boost}",
        Int64RangeQuery range => $"{range.Field}{(range.IncludeMin ? '[' : '{')}{range.Min} {range.Max}{(range.IncludeMax ? ']' : '}')}^{range.Boost}",
        TermQuery term => $"{term.Term}^{term.Boost}",
        MatchAllDocsQuery => "*",
        PrefixQuery prefix => $"{prefix.Prefix}*^{prefix.Boost}",
        _ => query.GetType().Name
    };

    private sealed record ModelDocument(Dictionary<string, double[]> Numbers, Dictionary<string, long[]> Integers, float Rating);

    private sealed class Model
    {
        /// <summary>The documents in the order they were added; a deleted one is <see langword="null"/>.</summary>
        internal List<ModelDocument?> Documents { get; } = [];

        /// <summary>The documents by the number that the searcher gives them.</summary>
        internal ModelDocument?[] Positions { get; private set; } = [];

        internal void ReadPositions(IndexSearcher searcher)
        {
            Positions = new ModelDocument?[DocumentCount];
            foreach (ScoreDoc found in searcher.Search(new MatchAllDocsQuery(), DocumentCount).ScoreDocs)
                Positions[found.DocId] = Documents[int.Parse(searcher.GetStoredFields(found.DocId)["id"][0], CultureInfo.InvariantCulture)];
        }

        internal Dictionary<int, double> Evaluate(Query query, IndexSearcher searcher)
        {
            switch (query)
            {
                case RangeQuery range:
                    return Matching(document => document.Numbers.TryGetValue(range.Field, out var values) && values.Any(value =>
                            (range.IncludeMin ? value >= range.Min : value > range.Min) && (range.IncludeMax ? value <= range.Max : value < range.Max)),
                        document => range.Boost * (range.Field == "rated" ? document.Rating : 1f));
                case Int64RangeQuery range:
                    return Matching(document => document.Integers.TryGetValue(range.Field, out var values) && values.Any(value =>
                            (range.IncludeMin ? value >= range.Min : value > range.Min) && (range.IncludeMax ? value <= range.Max : value < range.Max)),
                        _ => range.Boost);
                case BooleanQuery boolean:
                    return Combine(boolean, searcher);
                default:
                    // Text clauses on their own have their own tests.
                    return searcher.Search(query, DocumentCount).ScoreDocs.ToDictionary(found => found.DocId, found => (double)found.Score);
            }
        }

        private Dictionary<int, double> Matching(Func<ModelDocument, bool> matches, Func<ModelDocument, double> score)
        {
            var found = new Dictionary<int, double>();
            for (int position = 0; position < Positions.Length; position++)
            {
                if (Positions[position] is { } document && matches(document))
                    found[position] = score(document);
            }
            return found;
        }

        private Dictionary<int, double> Combine(BooleanQuery query, IndexSearcher searcher)
        {
            var clauses = query.Clauses.Select(clause => (clause.Occur, Found: Evaluate(clause.Query, searcher))).ToArray();
            bool required = clauses.Any(clause => clause.Occur == Occur.Must);
            int minimum = required ? query.MinimumNumberShouldMatch : Math.Max(1, query.MinimumNumberShouldMatch);
            var result = new Dictionary<int, double>();
            for (int document = 0; document < Positions.Length; document++)
            {
                if (clauses.Any(clause => clause.Occur == Occur.Must != clause.Found.ContainsKey(document) && clause.Occur != Occur.Should)
                    || clauses.Count(clause => clause.Occur == Occur.Should && clause.Found.ContainsKey(document)) < minimum)
                    continue;
                double score = clauses.Where(clause => clause.Occur != Occur.MustNot).Sum(clause => clause.Found.GetValueOrDefault(document));
                result[document] = score * query.Boost;
            }
            return result;
        }
    }
}

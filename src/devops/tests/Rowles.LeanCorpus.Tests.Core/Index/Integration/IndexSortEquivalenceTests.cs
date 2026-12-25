using System.Globalization;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// An index sort only changes the order of the documents, so a sorted index must give every answer, score and stored
/// value that the same documents give unsorted.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class IndexSortEquivalenceTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Documents = 400;
    private static readonly string[] s_words = ["go", "stop", "wait", "turn", "back"];

    public static TheoryData<string> Sorts => new() { "number down", "long", "long down", "name", "most tags", "stored number", "group then long down" };

    [Theory(DisplayName = "Index Sort: A sorted index answers like an unsorted one")]
    [MemberData(nameof(Sorts))]
    public void SortedIndex_AnswersLikeAnUnsortedOne(string sort)
    {
        Item[] items = [.. Enumerable.Range(0, Documents).Select(static id => new Item(id))];
        var (indexSort, expected) = Order(sort, items);
        using var plain = new Built(NewPath("plain"), items, null);
        using var sorted = new Built(NewPath("sorted"), items, indexSort);

        Assert.Equal(expected.Select(static item => item.Id), Enumerable.Range(0, Documents).Select(sorted.Id));
        Assert.NotEqual(Enumerable.Range(0, Documents), Enumerable.Range(0, Documents).Select(sorted.Id));

        foreach (var (name, query) in Queries())
        {
            string[] answer = plain.Answer(query);
            Assert.True(answer.Length > 0, name);
            Assert.Equal((name, string.Join(' ', answer)), (name, string.Join(' ', sorted.Answer(query))));
        }

        foreach (Built built in new[] { plain, sorted })
            built.CheckBlockSkipping();

        // The answers of both indexes could be wrong in the same way, so these come from the documents.
        foreach (Built built in new[] { plain, sorted })
        {
            Assert.Equal(Ids(items.Where(static item => item.Number is >= -20 and <= 30)), built.Matches(new RangeQuery("number", -20, 30)));
            Assert.Equal(Ids(items.Where(static item => item.Points.Any(static point => point is >= 10 and <= 20))), built.Matches(new RangeQuery("points", 10, 20)));
            Assert.Equal(Ids(items.Where(static item => item.Long is >= -40 and <= 25)), built.Matches(new Int64RangeQuery("long", -40, 25)));
            Assert.Equal(items.Where(static item => item.Number is not null).OrderByDescending(static item => item.Number).Take(20).Select(static item => Text(item.Number!.Value)),
                built.Top(SortField.Numeric("number", descending: true), id => Text(items[id].Number!.Value)));
            Assert.Equal(items.OrderBy(static item => item.Long).Take(20).Select(static item => Text(item.Long)),
                built.Top(SortField.Int64("long"), id => Text(items[id].Long)));
            Assert.Equal(items.OrderBy(static item => item.Name, StringComparer.Ordinal).Take(20).Select(static item => item.Name),
                built.Top(SortField.String("name"), id => items[id].Name));
            Assert.NotEmpty(Directory.GetFiles(built.Directory.DirectoryPath, "*.bkd"));
            Assert.NotEmpty(Directory.GetFiles(built.Directory.DirectoryPath, "*.bkdl"));
        }

        foreach (Item item in items)
        {
            Assert.Equal(plain.Describe(item.Id), sorted.Describe(item.Id));
            Assert.Equal(item.Id, sorted.NearestTo(item.Vector));
        }

        var report = IndexValidator.Check(sorted.Directory, new IndexCheckOptions { Deep = true });
        Assert.Empty(report.DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error).Select(static issue => issue.Message));
    }

    [Theory(DisplayName = "Index Sort: A field that later documents do not have can be committed")]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(200)]
    public void FieldOnlyInTheFirstDocument_CanBeCommitted(int documents)
    {
        string path = NewPath("rare-" + documents);
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, IndexSort = new IndexSort(SortField.Numeric("order")) }))
        {
            for (int id = 0; id < documents; id++)
            {
                var document = new LeanDocument();
                document.Add(new NumericField("order", documents - id));
                document.Add(new TextField("body", "word"));
                if (id == 0)
                    document.Add(new TextField("note", "rare rare"));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var committed = new MMapDirectory(path);
        using var searcher = new IndexSearcher(committed);
        Assert.Equal(documents, searcher.Count(new TermQuery("body", "word")));
        // The first document added is the last in the sorted order.
        var hit = Assert.Single(searcher.Search(new PhraseQuery("note", "rare", "rare"), 10, TestContext.Current.CancellationToken).ScoreDocs);
        Assert.Equal(documents - 1, hit.DocId);
        Assert.Equal(2, Assert.Single(searcher.GetSegmentReaders()).GetFieldLength(documents - 1, "note"));
    }

    private static (IndexSort Sort, IEnumerable<Item> Expected) Order(string sort, Item[] items) => sort switch
    {
        "number down" => (new(SortField.Numeric("number", descending: true)), items.OrderByDescending(static item => item.Number ?? 0)),
        "long" => (new(SortField.Int64("long")), items.OrderBy(static item => item.Long)),
        "long down" => (new(SortField.Int64("long", descending: true)), items.OrderByDescending(static item => item.Long)),
        "name" => (new(SortField.String("name")), items.OrderBy(static item => item.Name, StringComparer.Ordinal)),
        "most tags" => (new(new SortField(SortFieldType.String, "tags", selector: SortValueSelector.Max)), items.OrderBy(static item => item.Tags.Max(StringComparer.Ordinal), StringComparer.Ordinal)),
        "stored number" => (new(SortField.Numeric("kept")), items.OrderBy(static item => item.Kept)),
        _ => (new(SortField.String("group"), SortField.Int64("long", descending: true)),
            items.OrderBy(static item => item.Group, StringComparer.Ordinal).ThenByDescending(static item => item.Long)),
    };

    private static IEnumerable<(string Name, Query Query)> Queries()
    {
        foreach (string word in s_words)
            yield return (word, new TermQuery("body", word));
        yield return ("either word", Either("body", "go", "back"));
        yield return ("two words", new PhraseQuery("body", "go", "stop"));
        yield return ("a word twice", new PhraseQuery("body", "go", "go"));
        yield return ("around a word", new PhraseQuery("body", "stop", "go", "stop"));
        yield return ("near", new PhraseQuery("body", 3, "turn", "back"));
        yield return ("a rare field", new TermQuery("note", "rare"));
        yield return ("a name", new TermQuery("name", "name-7"));
        yield return ("numbers", new RangeQuery("number", -20, 30));
        yield return ("numbers without a column", new RangeQuery("points", 10, 20));
        yield return ("longs", new Int64RangeQuery("long", -40, 25));
        yield return ("near a place", new GeoDistanceQuery("place", 50, 0, 200_000));
        yield return ("near a point", new XYDistanceQuery("point", new XYPoint(0, 0), 25));
        foreach (SpatialRelation relation in Enum.GetValues<SpatialRelation>())
        {
            var area = relation == SpatialRelation.Contains ? new XYRectangle(1, 1, 2, 2) : new XYRectangle(-20, -20, 0, 0);
            yield return ($"shapes: {relation}", new XYShapeQuery("area", relation, area));
        }
    }

    private static BooleanQuery Either(string field, params string[] words)
    {
        var query = new BooleanQuery.Builder();
        foreach (string word in words)
            query.Add(new TermQuery(field, word), Occur.Should);
        return query.Build();
    }

    private string NewPath(string name)
    {
        string path = Path.Combine(fixture.Path, $"sort-equivalence-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static int[] Ids(IEnumerable<Item> items) => [.. items.Select(static item => item.Id)];

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private sealed class Item
    {
        public Item(int id)
        {
            var random = new Random(id); // NOSONAR: S2245, a fixed seed makes the documents the same in both indexes.
            Id = id;
            Number = id % 5 == 3 ? null : random.Next(-50, 50) + 0.5;
            Long = random.Next(-50, 50);
            Kept = random.Next(0, 40);
            Name = $"name-{random.Next(0, 60)}";
            Group = $"group-{id % 4}";
            Tags = [.. Enumerable.Range(0, 1 + random.Next(0, 3)).Select(_ => $"tag-{random.Next(0, 30):00}")];
            Points = [.. Enumerable.Range(0, id % 3).Select(_ => (double)random.Next(0, 40))];
            Body = string.Join(' ', Enumerable.Range(0, 1 + random.Next(0, 30)).Select(_ => s_words[random.Next(0, s_words.Length)]));
            Boost = 1 + (id % 3);
            Latitude = 50 + (random.NextDouble() * 4) - 2;
            Longitude = (random.NextDouble() * 4) - 2;
            X = random.Next(-40, 40);
            Y = random.Next(-40, 40);
            Vector = [.. Enumerable.Range(0, 8).Select(_ => (float)(random.NextDouble() - 0.5))];
        }

        public int Id { get; }
        public double? Number { get; }
        public long Long { get; }
        public double Kept { get; }
        public string Name { get; }
        public string Group { get; }
        public string[] Tags { get; }
        public double[] Points { get; }
        public string Body { get; }
        public float Boost { get; }
        public double Latitude { get; }
        public double Longitude { get; }
        public float X { get; }
        public float Y { get; }
        public float[] Vector { get; }

        public LeanDocument ToDocument()
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", Id.ToString(CultureInfo.InvariantCulture)));
            if (Number is { } number)
                document.Add(new NumericField("number", number));
            document.Add(new Int64Field("long", Long));
            document.Add(new NumericField("kept", Kept, stored: true, boost: 1));
            document.Add(new StringField("name", Name));
            document.Add(new StringField("group", Group));
            foreach (string tag in Tags)
                document.Add(new StringField("tags", tag, stored: false, boost: 1));
            foreach (double point in Points)
                document.Add(new NumericField("points", point, stored: false, boost: 1));
            document.Add(new TextField("body", Body, stored: true, boost: Boost, indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
            document.Add(new TextField("plain", Body));
            if (Id < 5)
                document.Add(new TextField("note", "rare " + Id));
            document.Add(new BinaryField("bytes", new[] { (byte)Id, (byte)(Id * 3) }));
            document.Add(new GeoPointField("place", Latitude, Longitude));
            document.Add(new XYPointField("point", X, Y));
            document.Add(new XYShapeField("area", new XYRectangle(X, Y, X + 5, Y + 3)));
            document.Add(new VectorField("vector", Vector));
            return document;
        }
    }

    private sealed class Built : IDisposable
    {
        private readonly IndexSearcher _searcher;
        private readonly SegmentReader _reader;
        private readonly Dictionary<int, int> _documents;
        private readonly double[] _numbers;
        private readonly long[] _longs;
        private readonly ShapeDocValuesReader _shapes;

        public Built(string path, Item[] items, IndexSort? sort)
        {
            Directory = new MMapDirectory(path);
            using (var writer = new IndexWriter(Directory, new IndexWriterConfig
            {
                Schema = FieldUsageSchemas.SortAndFacet,
                IndexSort = sort, DefaultAnalyser = new MarkingAnalyser(), StorePayloads = true, StoreTermVectors = true, DurableCommits = false,
            }))
            {
                foreach (Item item in items)
                    writer.AddDocument(item.ToDocument());
                writer.Commit();
            }
            _searcher = new IndexSearcher(Directory);
            _reader = Assert.Single(_searcher.GetSegmentReaders());
            _documents = Enumerable.Range(0, items.Length).ToDictionary(Id);
            _numbers = _reader.GetNumericDocValues("number")!;
            _longs = _reader.GetInt64DocValues("long")!;
            _shapes = ShapeDocValuesReader.Open(Assert.Single(System.IO.Directory.GetFiles(path, "*.dvg")));
        }

        public MMapDirectory Directory { get; }

        public int Id(int document) => int.Parse(_reader.GetStoredFields(document)["id"][0], CultureInfo.InvariantCulture);

        public string[] Answer(Query query)
        {
            var results = _searcher.Search(query, Documents, TestContext.Current.CancellationToken);
            Assert.Equal(results.TotalHits, results.ScoreDocs.Length);
            // The best few come from a search that may skip documents, so their scores must be the best of all.
            var best = _searcher.Search(query, 5, TestContext.Current.CancellationToken);
            Assert.Equal(results.ScoreDocs.Take(5).Select(static hit => hit.Score), best.ScoreDocs.Select(static hit => hit.Score));
            return [.. results.ScoreDocs.Select(hit => $"{Id(hit.DocId)}:{Text(hit.Score)}").Order(StringComparer.Ordinal)];
        }

        /// <summary>A search that skips blocks by their highest frequency and shortest length finds the same best scores.</summary>
        public void CheckBlockSkipping()
        {
            using var skipping = new IndexSearcher(Directory, new IndexSearcherConfig { EnableBlockMaxWand = true });
            for (int first = 0; first < s_words.Length; first++)
            {
                for (int second = first + 1; second < s_words.Length; second++)
                {
                    var query = Either("plain", s_words[first], s_words[second]); // Block skipping is off for a field with boosts.
                    Assert.Equal(_searcher.Search(query, 3, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.Score),
                        skipping.Search(query, 3, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.Score));
                }
            }
            Assert.True(skipping.BlockMaxWandSegmentSearches > 0);
        }

        public int[] Matches(Query query)
            => [.. _searcher.Search(query, Documents, TestContext.Current.CancellationToken).ScoreDocs.Select(hit => Id(hit.DocId)).Order()];

        public string[] Top(SortField sort, Func<int, string> value)
            => [.. _searcher.Search(new MatchAllDocsQuery(), 20, sort).ScoreDocs.Select(hit => value(Id(hit.DocId)))];

        public int NearestTo(float[] vector)
            => Id(_searcher.Search(new VectorQuery("vector", vector, topK: 1, efSearch: 200), 1, TestContext.Current.CancellationToken).ScoreDocs[0].DocId);

        /// <summary>Everything the segment keeps for a document, by name.</summary>
        public string Describe(int id)
        {
            int document = _documents[id];
            var lines = new List<string>();
            foreach (var (field, values) in _reader.GetStoredFields(document).OrderBy(static entry => entry.Key, StringComparer.Ordinal))
                lines.Add($"{field} {string.Join(',', values)}");
            foreach (string field in new[] { "body", "note" })
                lines.Add($"{field} length {_reader.GetFieldLength(document, field)}");
            lines.Add($"columns {Text(_numbers[document])} {_longs[document]} {Convert.ToHexString(_shapes.ReadRecordBytes("area", document))}");
            lines.Add(_reader.TryGetNumericValue("number", document, out double number) ? "number " + Text(number) : "no number");
            lines.Add(_reader.TryGetSortedSetDocValues("tags", document, out var tags) ? string.Join(',', tags) : "no tags");
            lines.Add(_reader.TryGetBinaryDocValues("bytes", document, out var bytes) ? string.Join(',', bytes.Select(Convert.ToHexString)) : "no bytes");
            foreach (var (field, terms) in _reader.GetTermVectors(document)!.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
            {
                foreach (TermVectorEntry term in terms.OrderBy(static entry => entry.Term, StringComparer.Ordinal))
                {
                    lines.Add($"{field} {term.Term} {term.Freq} {string.Join(',', term.Positions)} {string.Join(',', term.StartOffsets ?? [])} {string.Join(',', term.EndOffsets ?? [])} "
                        + string.Join(',', (term.Payloads ?? []).Select(static payload => Convert.ToHexString(payload ?? []))));
                }
            }
            foreach (string word in s_words)
                lines.Add($"{word} {Positions(document, word)}");
            return string.Join('\n', lines);
        }

        // Not a using variable, because the cursor is a struct and has to be passed by reference.
        private string Positions(int document, string word)
        {
            var postings = _reader.GetPostingsEnumWithPositions("body\0" + word);
            try
            {
                if (!postings.Advance(document) || postings.DocId != document)
                    return "none";
                int[] positions = postings.GetCurrentPositions().ToArray();
                var parts = new List<string> { postings.Freq.ToString(CultureInfo.InvariantCulture) };
                for (int i = 0; i < positions.Length; i++)
                    parts.Add($"{positions[i]}={Convert.ToHexString(postings.GetPayload(i))}");
                return string.Join(' ', parts);
            }
            finally
            {
                postings.Dispose();
            }
        }

        public void Dispose()
        {
            _shapes.Dispose();
            _searcher.Dispose();
            Directory.Dispose();
        }
    }

    /// <summary>Splits at spaces and marks some words with their place, others with nothing.</summary>
    private sealed class MarkingAnalyser : IThreadLocalAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            int start = 0;
            for (int place = 0; start < input.Length; place++)
            {
                int length = input[start..].IndexOf(' ');
                if (length < 0)
                    length = input.Length - start;
                sink.Add(input.Slice(start, length), start, start + length, positionIncrement: 1,
                    payload: (place % 3) switch { 0 => [(byte)place], 1 => [(byte)place, (byte)length], _ => null });
                start += length + 1;
            }
        }

        public IAnalyser CreateThreadLocalAnalyser() => new MarkingAnalyser();
    }
}

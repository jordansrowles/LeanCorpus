using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Foundation;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Every way to sort results is compared with the documents sorted in memory: single and repeated values, missing
/// values, values that are only indexed or only stored, distances, several sorts together, pages, and indexes that are
/// themselves sorted.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SortedSearchReferenceTests : IClassFixture<TestDirectoryFixture>
{
    private const int Documents = 240;
    private static readonly GeoPoint MapOrigin = new(12, 176);
    private static readonly XYPoint FlatOrigin = new(3, -2);
    private static readonly string[] Texts = ["", "Zebra", "apple", "apples", "éclair", "\uFF5E", "\U0001F600", "10", "9"];

    private static readonly Order[] SingleOrders =
    [
        .. Both(static down => new Order(new SortField(SortFieldType.Score, string.Empty, down), (a, b) => Turn(a.Score.CompareTo(b.Score), down))),
        .. Both(static down => new Order(new SortField(SortFieldType.DocId, string.Empty, down), (a, b) => Turn(a.DocId.CompareTo(b.DocId), down))),
        .. Both(static down => Number(SortField.Numeric("number", down), static item => item.Number)),
        .. Both(static down => Number(SortField.SortedNumeric("numbers", SortValueSelector.Min, down), static item => item.Numbers)),
        .. Both(static down => Number(SortField.SortedNumeric("numbers", SortValueSelector.Max, down), static item => item.Numbers)),
        .. Both(static down => Number(SortField.Numeric("mixedNumber", down), static item => item.MixedNumber)),
        .. Both(static down => Number(SortField.Numeric("storedNumber", down), static item => item.StoredNumber)),
        .. Both(static down => Number(SortField.Numeric("absent", down), static _ => [])),
        .. Both(static down => Whole(SortField.Int64("whole", down), static item => item.Whole)),
        .. Both(static down => Whole(SortField.SortedInt64("wholes", SortValueSelector.Min, down), static item => item.Wholes)),
        .. Both(static down => Whole(SortField.SortedInt64("wholes", SortValueSelector.Max, down), static item => item.Wholes)),
        .. Both(static down => Whole(SortField.Int64("mixedWhole", down), static item => item.MixedWhole)),
        .. Both(static down => Whole(SortField.Int64("storedWhole", down), static item => item.StoredWhole)),
        .. Both(static down => Number(SortField.Numeric("whole", down), static item => [.. item.Whole.Select(static value => (double)value)])),
        .. Both(static down => Number(SortField.Numeric("mixedWhole", down), static item => [.. item.MixedWhole.Select(static value => (double)value)])),
        .. Both(static down => Number(SortField.SortedNumeric("wholes", SortValueSelector.Min, down), static item => [.. item.Wholes.Select(static value => (double)value)])),
        .. Both(static down => Number(SortField.SortedNumeric("wholes", SortValueSelector.Max, down), static item => [.. item.Wholes.Select(static value => (double)value)])),
        .. Both(static down => Text(SortField.String("bytes", down), static item => item.Bytes)),
        .. Both(static down => Text(SortField.String("name", down), static item => item.Name)),
        .. Both(static down => Text(new SortField(SortFieldType.String, "names", down), static item => item.Names)),
        .. Both(static down => Text(new SortField(SortFieldType.String, "names", down, SortValueSelector.Max), static item => item.Names)),
        .. Both(static down => Text(SortField.String("mixedName", down), static item => item.MixedName)),
        .. Both(static down => Text(SortField.String("storedName", down), static item => item.StoredName)),
        .. Both(static down => Distance(SortField.GeoDistance("place", MapOrigin, down), static item => item.Places.Select(static at => GeoEncodingUtils.HaversineDistance(
            MapOrigin.Latitude, MapOrigin.Longitude, GeoEncodingUtils.DecodeLat(GeoEncodingUtils.EncodeLat(at.Y)), GeoEncodingUtils.DecodeLon(GeoEncodingUtils.EncodeLon(at.X)))))),
        .. Both(static down => Distance(SortField.XYDistance("spot", FlatOrigin, down), static item => item.Spots.Select(static at => Math.Sqrt(((double)at.X - FlatOrigin.X) * ((double)at.X - FlatOrigin.X) + ((double)at.Y - FlatOrigin.Y) * ((double)at.Y - FlatOrigin.Y)))))
    ];

    private readonly TestDirectoryFixture _fixture;

    public SortedSearchReferenceTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Sorting: Every order matches the documents sorted in memory")]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void EveryOrder_MatchesTheDocumentsSortedInMemory(int segments, bool parallel)
    {
        using var index = new SortedIndex(_fixture, segments, sort: null);
        index.CheckEveryOrder(new IndexSearcherConfig { ParallelSearch = parallel, MaxConcurrency = 3 });
    }

    [Theory(DisplayName = "Sorting: Results that are sorted again match the documents sorted in memory")]
    [InlineData(1)]
    [InlineData(4)]
    public void SortedAgain_MatchesTheDocumentsSortedInMemory(int segments)
    {
        using var index = new SortedIndex(_fixture, segments, sort: null);
        index.CheckRescoring();
    }

    [Fact(DisplayName = "Sorting: Several indexes searched together match the documents sorted in memory")]
    public void SeveralIndexes_MatchTheDocumentsSortedInMemory()
    {
        using var first = new SortedIndex(_fixture, segments: 2, sort: null);
        using var second = new SortedIndex(_fixture, segments: 1, sort: null, seed: 8);
        using var searcher = new MultiReader([first.Directory, second.Directory]);
        using var firstSearcher = new IndexSearcher(first.Directory);
        using var secondSearcher = new IndexSearcher(second.Directory);
        foreach (var (kind, query, matches) in Queries())
        {
            List<Hit> hits = [.. first.Hits(firstSearcher, query, matches, 0), .. second.Hits(secondSearcher, query, matches, firstSearcher.Stats.TotalDocCount)];
            foreach (Order[] orders in Orders())
                Compare($"{kind} by {Describe(orders)}", hits, orders, count => searcher.Search(query, count, Fields(orders)), (after, count) => searcher.SearchAfter(after, query, count, Fields(orders)));
        }
    }

    public static TheoryData<int> SortedIndexes => [.. Enumerable.Range(0, SingleOrders.Length).Where(static i => CanSortAnIndex(SingleOrders[i]))];

    [Theory(DisplayName = "Sorting: A sorted index keeps its order and gives the same answers")]
    [MemberData(nameof(SortedIndexes))]
    public void SortedIndex_KeepsItsOrderAndGivesTheSameAnswers(int number)
    {
        Order order = SingleOrders[number];
        using var index = new SortedIndex(_fixture, segments: 3, new IndexSort(order.Field));
        index.CheckPhysicalOrder([order]);
        index.CheckOrders([[order], [SingleOrders[(number + 5) % SingleOrders.Length]]]);
        index.Merge();
        index.CheckPhysicalOrder([order]);
        index.CheckOrders([[order]]);
    }

    [Fact(DisplayName = "Sorting: An index sorted by several fields keeps its order")]
    public void IndexSortedBySeveralFields_KeepsItsOrder()
    {
        Order[] able = [.. SingleOrders.Where(CanSortAnIndex)];
        var random = new Random(17); // NOSONAR: S2245, repeatable test documents.
        for (int round = 0; round < 6; round++)
        {
            Order[] orders = [.. random.GetItems(able, 3).DistinctBy(static order => order.Field.FieldName)];
            using var index = new SortedIndex(_fixture, segments: 3, new IndexSort(Fields(orders)));
            index.CheckPhysicalOrder(orders);
            index.Merge();
            index.CheckPhysicalOrder(orders);
            index.CheckOrders([orders, [orders[0]]]);
        }
    }

    [Theory(DisplayName = "Sorting: Only trustworthy segments from before 4.3 stop early")]
    [InlineData("number", SortFieldType.Numeric, true)]
    [InlineData("numbers", SortFieldType.Numeric, true)]
    [InlineData("mixedNumber", SortFieldType.Numeric, false)]
    [InlineData("storedNumber", SortFieldType.Numeric, true)]
    [InlineData("whole", SortFieldType.Int64, true)]
    [InlineData("mixedWhole", SortFieldType.Int64, false)]
    [InlineData("storedWhole", SortFieldType.Int64, true)]
    [InlineData("id", SortFieldType.String, true)]
    [InlineData("name", SortFieldType.String, false)]
    [InlineData("names", SortFieldType.String, false)]
    [InlineData("mixedName", SortFieldType.String, false)]
    [InlineData("storedName", SortFieldType.String, true)]
    public void SegmentsFromBefore43_StopEarlyOnlyWhenTrustworthy(string name, SortFieldType type, bool trustworthy)
    {
        var field = new SortField(type, name);
        using var index = new SortedIndex(_fixture, segments: 2, new IndexSort(field));
        using var searcher = new IndexSearcher(index.Directory);
        var query = new TermQuery("body", "stone");
        Assert.True(searcher.Search(query, 5, field).IsPartial);

        Assert.All(searcher.GetSegmentReaders(), reader => Assert.Equal(trustworthy, reader.IsOrderedAsSearched(field)));

        // Only 4.3 and later record the versions of a segment's files.
        OldIndexFormat.RemoveFileRecords(index.Path);
        using var old = new IndexSearcher(index.Directory);
        Assert.Equal(trustworthy, old.Search(query, 5, field).IsPartial);

        // Migration records the versions, which must not make an order trusted that was not before.
        foreach (string norms in Directory.GetFiles(index.Path, "*.nrm"))
            OldIndexFormat.SetFormatVersion(norms, CodecConstants.NormsVersion - 1);
        var migration = IndexCodecMigrator.Migrate(index.Directory, new IndexCodecMigrationOptions { DryRun = false });
        Assert.True(migration.Succeeded, string.Join("; ", migration.Issues.Select(static issue => issue.Message)));
        using var migrated = new IndexSearcher(index.Directory);
        Assert.All(migrated.GetSegmentReaders(), static reader => Assert.True(reader.Info.HasFormatVersions));
        Assert.Equal(trustworthy, migrated.Search(query, 5, field).IsPartial);
    }

    [Fact(DisplayName = "Sorting: Segments from before 4.4 that ignored whole numbers give the right answers")]
    public void SegmentsFromBefore44ThatIgnoredWholeNumbers_GiveTheRightAnswers()
    {
        // Earlier versions kept such documents as they came, and still called that the order of the numbers.
        using var index = new SortedIndex(_fixture, segments: 3, new IndexSort(SortField.Numeric("absent")));
        OldIndexFormat.RemoveMetadataChecksums(index.Path);
        foreach (string file in Directory.GetFiles(index.Path, "*.seg"))
        {
            string segment = File.ReadAllText(file);
            string changed = segment.Replace("Numeric:absent:False", "Numeric:mixedWhole:False", StringComparison.Ordinal);
            Assert.NotEqual(segment, changed);
            File.WriteAllText(file, changed);
        }

        index.CheckOrders([[SingleOrders.Single(static order => order.Field is { FieldName: "mixedWhole", Type: SortFieldType.Numeric, Descending: false })]]);
    }

    [Fact(DisplayName = "Sorting: Segments from before 4.3 in another order give the right answers")]
    public void SegmentsFromBefore43InAnotherOrder_GiveTheRightAnswers()
    {
        // Earlier versions placed a document by its last text value and still called that order the lowest value first.
        Order highest = SingleOrders.Single(static order => order.Field is { FieldName: "names", Selector: SortValueSelector.Max, Descending: false });
        Order lowest = SingleOrders.Single(static order => order.Field is { FieldName: "names", Selector: SortValueSelector.Min, Descending: false });
        using var index = new SortedIndex(_fixture, segments: 3, new IndexSort(highest.Field));
        OldIndexFormat.RemoveFileRecords(index.Path);
        foreach (string file in Directory.GetFiles(index.Path, "*.seg"))
        {
            string segment = File.ReadAllText(file);
            string changed = segment.Replace("String:names:False:Max", "String:names:False", StringComparison.Ordinal);
            Assert.NotEqual(segment, changed);
            File.WriteAllText(file, changed);
        }

        index.CheckOrders([[lowest]]);
        index.Merge();
        index.CheckOrders([[lowest]]);
    }

    #region Reference

    private static bool CanSortAnIndex(Order order) => order.Field.Type is SortFieldType.Numeric or SortFieldType.Int64 or SortFieldType.String;

    private static (string Kind, Query Query, Func<Item, bool> Matches)[] Queries() =>
    [
        ("everything", new MatchAllDocsQuery(), static _ => true),
        ("a word", new TermQuery("body", "stone"), static item => item.Stones > 0),
        ("a constant score", new ConstantScoreQuery(new TermQuery("body", "stone"), 3), static item => item.Stones > 0),
        ("either word", new BooleanQuery.Builder().Add(new TermQuery("body", "stone"), Occur.Should).Add(new TermQuery("body", "even"), Occur.Should).Build(), static item => item.Stones > 0 || item.Id % 2 == 0)
    ];

    private static IEnumerable<Order[]> Orders()
    {
        foreach (Order order in SingleOrders)
            yield return [order];
        var random = new Random(3); // NOSONAR: S2245, repeatable test documents.
        for (int i = 0; i < 40; i++)
            yield return random.GetItems(SingleOrders, 2 + i % 2);
    }

    /// <summary>Requires the first results, and pages of results joined together, to be the documents in the expected order.</summary>
    private static void Compare(string name, List<Hit> hits, Order[] orders, Func<int, TopDocs> search, Func<ScoreDoc, int, TopDocs> after)
    {
        List<Hit> expected = SortInMemory(hits, orders);
        foreach (int count in new[] { 1, 6, 50, Documents * 2 })
        {
            TopDocs results = search(count);
            Same($"{name}, first {count}", expected.Take(count), results);

            // A sorted index stops early and says so.
            Assert.True(results.IsPartial ? results.TotalHits >= results.ScoreDocs.Length && results.TotalHits <= expected.Count : results.TotalHits == expected.Count, $"{name} counted {results.TotalHits} instead of {expected.Count}");
            if (!results.IsPartial)
                Assert.All(results.ScoreDocs, hit => Assert.Equal(expected.Find(item => item.DocId == hit.DocId).Score, hit.Score, 1e-5f));
        }

        for (int from = 0; from < expected.Count; from += 37)
            Same($"{name}, after {from}", expected.Skip(from + 1).Take(37), after(new ScoreDoc(expected[from].DocId, expected[from].Score), 37));
    }

    private static List<Hit> SortInMemory(List<Hit> hits, Order[] orders)
    {
        var expected = new List<Hit>(hits);
        expected.Sort((a, b) =>
        {
            foreach (Order order in orders)
            {
                int comparison = order.Compare(a, b);
                if (comparison != 0)
                    return comparison;
            }

            return a.DocId.CompareTo(b.DocId);
        });
        return expected;
    }

    private static void Same(string name, IEnumerable<Hit> expected, TopDocs results)
    {
        int[] wanted = [.. expected.Select(static hit => hit.DocId)];
        int[] found = [.. results.ScoreDocs.Select(static hit => hit.DocId)];
        int at = Enumerable.Range(0, Math.Min(wanted.Length, found.Length)).FirstOrDefault(i => wanted[i] != found[i], -1);
        Assert.True(wanted.SequenceEqual(found), $"{name}: {found.Length} of {wanted.Length} documents, first difference at {at}");
    }

    private static Order[] Both(Func<bool, Order> create) => [create(false), create(true)];

    private static int Turn(int comparison, bool down) => down ? -comparison : comparison;

    private static Order Number(SortField field, Func<Item, IEnumerable<double>> values)
    {
        double Key(Hit hit) => values(hit.Item).DefaultIfEmpty().Aggregate(field.Selector == SortValueSelector.Max ? Math.Max : Math.Min);
        return new Order(field, (a, b) => Turn(Key(a).CompareTo(Key(b)), field.Descending));
    }

    private static Order Whole(SortField field, Func<Item, IEnumerable<long>> values)
    {
        long Key(Hit hit) => values(hit.Item).DefaultIfEmpty().Aggregate(field.Selector == SortValueSelector.Max ? Math.Max : Math.Min);
        return new Order(field, (a, b) => Turn(Key(a).CompareTo(Key(b)), field.Descending));
    }

    private static Order Text(SortField field, Func<Item, IEnumerable<string>> values)
    {
        string Key(Hit hit)
        {
            string[] sorted = [.. values(hit.Item).DefaultIfEmpty(string.Empty).Order(StringComparer.Ordinal)];
            return field.Selector == SortValueSelector.Max ? sorted[^1] : sorted[0];
        }

        return new Order(field, (a, b) => Turn(string.CompareOrdinal(Key(a), Key(b)), field.Descending), (a, b) => Turn(values(a.Item).Any().CompareTo(values(b.Item).Any()), field.Descending));
    }

    /// <summary>A document without a point is last in both directions.</summary>
    private static Order Distance(SortField field, Func<Item, IEnumerable<double>> distances)
    {
        return new Order(field, (a, b) =>
        {
            double left = distances(a.Item).DefaultIfEmpty(double.NaN).Min();
            double right = distances(b.Item).DefaultIfEmpty(double.NaN).Min();
            if (double.IsNaN(left) || double.IsNaN(right))
                return double.IsNaN(left).CompareTo(double.IsNaN(right));
            return Turn(left.CompareTo(right), field.Descending);
        });
    }

    private static SortField[] Fields(Order[] orders) => [.. orders.Select(static order => order.Field)];

    private static string Describe(Order[] orders)
        => string.Join(", then ", orders.Select(static order => $"{order.Field.Type} {order.Field.FieldName} {(order.Field.Descending ? "down" : "up")} {order.Field.Selector}"));

    private sealed record Order(SortField Field, Comparison<Hit> Compare, Comparison<Hit>? CompareMissing = null)
    {
        /// <summary>A sorted index also keeps missing text apart from empty text, which searches treat as equal.</summary>
        public int ComparePlaces(Hit a, Hit b) => Compare(a, b) is var comparison and not 0 ? comparison : CompareMissing?.Invoke(a, b) ?? 0;
    }

    private readonly record struct Hit(int DocId, float Score, Item Item);

    private sealed record Item(
        int Id, int Stones, double[] Number, double[] Numbers, double[] MixedNumber, double[] StoredNumber,
        long[] Whole, long[] Wholes, long[] MixedWhole, long[] StoredWhole,
        string[] Name, string[] Names, string[] MixedName, string[] StoredName, string[] Bytes,
        (float X, float Y)[] Places, (float X, float Y)[] Spots);

    #endregion

    #region Index

    private sealed class SortedIndex : IDisposable
    {
        private readonly Dictionary<int, Item> _items = [];
        private readonly IndexSort? _sort;

        public SortedIndex(TestDirectoryFixture fixture, int segments, IndexSort? sort, int seed = 5)
        {
            _sort = sort;
            Path = System.IO.Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Path);
            Directory = new MMapDirectory(Path);
            var random = new Random(seed); // NOSONAR: S2245, repeatable test documents.
            using var writer = Open();
            for (int id = 0; id < Documents; id++)
            {
                writer.AddDocument(Create(random, id));
                if ((id + 1) % (Documents / segments) == 0)
                    writer.Commit();
            }

            for (int id = 3; id < Documents; id += 7)
            {
                writer.DeleteDocuments(new TermQuery("id", id.ToString(CultureInfo.InvariantCulture)));
                _items.Remove(id);
            }

            writer.Commit();
        }

        public string Path { get; }

        public MMapDirectory Directory { get; }

        public void Dispose() => Directory.Dispose();

        public void Merge()
        {
            using var writer = Open();
            writer.ForceMerge(1);
            writer.Commit();
        }

        public void CheckEveryOrder(IndexSearcherConfig config) => CheckOrders(Orders(), config);

        public void CheckOrders(IEnumerable<Order[]> everyOrder, IndexSearcherConfig? config = null)
        {
            using var searcher = new IndexSearcher(Directory, config ?? new IndexSearcherConfig());
            (string Kind, Query Query, List<Hit> Hits)[] searches = [.. Queries().Select(search => (search.Kind, search.Query, Hits(searcher, search.Query, search.Matches, 0)))];
            foreach (Order[] orders in everyOrder)
            {
                SortField[] fields = Fields(orders);
                SortField[] unique = [.. fields, SortField.DocId];
                foreach (var (kind, query, hits) in searches)
                {
                    string name = $"{kind} by {Describe(orders)}";
                    Compare(name, hits, orders, count => searcher.Search(query, count, fields), (after, count) => searcher.SearchAfter(after, query, count, fields));
                    Compare($"{name} from values", hits, orders, count => searcher.Search(query, count, fields, new SearchOptions { Timeout = TimeSpan.FromMinutes(5) }),
                        (after, count) => searcher.SearchAfter(searcher.CaptureSortValues(after, unique), query, count, unique));
                }
            }
        }

        /// <summary>Sorts part of the results of a first search, which arrive in no useful order, by every order.</summary>
        public void CheckRescoring()
        {
            using var searcher = new IndexSearcher(Directory);
            var random = new Random(11); // NOSONAR: S2245, repeatable test documents.
            foreach (var (kind, query, matches) in Queries())
            {
                Hit[] shuffled = [.. Hits(searcher, query, matches, 0)];
                random.Shuffle(shuffled);
                List<Hit> first = [.. shuffled.Take(shuffled.Length - 20)];
                var firstPass = new TopDocs(1234, [.. first.Select(static hit => new ScoreDoc(hit.DocId, hit.Score))], isPartial: true);
                foreach (Order[] orders in Orders())
                {
                    List<Hit> expected = SortInMemory(first, orders);
                    var rescorer = new SortRescorer(Fields(orders));
                    foreach (int count in new[] { 1, 6, first.Count, Documents * 2 })
                    {
                        TopDocs results = rescorer.Rescore(searcher, firstPass, count);
                        Same($"{kind} sorted again by {Describe(orders)}, first {count}", expected.Take(count), results);
                        Assert.Equal(expected.Take(count).Select(static hit => hit.Score), results.ScoreDocs.Select(static hit => hit.Score));
                        Assert.Equal((1234, true), (results.TotalHits, results.IsPartial));
                    }
                    Assert.Empty(rescorer.Rescore(searcher, firstPass, 0).ScoreDocs);
                    Assert.Empty(rescorer.Rescore(searcher, TopDocs.Empty, 5).ScoreDocs);
                }
            }
        }

        /// <summary>Documents in each segment have to be in the order of the index, and in the order they were added when that is equal.</summary>
        public void CheckPhysicalOrder(Order[] orders)
        {
            using var searcher = new IndexSearcher(Directory);
            List<Hit> hits = Hits(searcher, new MatchAllDocsQuery(), static _ => true, 0);
            foreach (var reader in searcher.GetSegmentReaders())
            {
                Hit[] segment = [.. hits.Where(hit => hit.DocId >= reader.DocBase && hit.DocId < reader.DocBase + reader.MaxDoc)];
                for (int i = 1; i < segment.Length; i++)
                {
                    int comparison = orders.Select(order => order.ComparePlaces(segment[i - 1], segment[i])).FirstOrDefault(static value => value != 0);
                    Assert.True(comparison < 0 || (comparison == 0 && segment[i - 1].Item.Id < segment[i].Item.Id), $"{Describe(orders)}: document {segment[i - 1].Item.Id} is before {segment[i].Item.Id}");
                }
            }
        }

        public List<Hit> Hits(IndexSearcher searcher, Query query, Func<Item, bool> matches, int start)
        {
            List<Hit> hits = [.. searcher.Search(query, int.MaxValue).ScoreDocs.Select(hit => new Hit(start + hit.DocId, hit.Score, _items[int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture)])).OrderBy(static hit => hit.DocId)];
            Assert.Equal(_items.Values.Where(matches).Select(static item => item.Id), hits.Select(static hit => hit.Item.Id).Order());
            return hits;
        }

        private IndexWriter Open() => new(Directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, IndexSort = _sort });

        private LeanDocument Create(Random random, int id)
        {
            T[] Some<T>(int most, Func<T> create) => [.. Enumerable.Range(0, random.Next(most + 1)).Select(_ => create())];
            double Number() => random.Next(-6, 7) / 4.0;
            long Whole() => random.Next(3) switch { 0 => random.Next(-3, 4), 1 => long.MaxValue - random.Next(3), _ => (1L << 53) + random.Next(4) };
            string Text() => Texts[random.Next(Texts.Length)];

            var document = new LeanDocument();
            document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
            int stones = random.Next(4);
            document.Add(new TextField("body", string.Join(' ', Enumerable.Repeat("stone", stones).Append(id % 2 == 0 ? "even" : "odd"))));

            double[] mixedNumber = Some(1, Number);
            foreach (double value in mixedNumber)
                document.Add(new NumericField("mixedNumber", value, stored: random.Next(2) == 0, boost: 1, storeDocValues: random.Next(2) == 0));
            long[] mixedWhole = Some(1, Whole);
            foreach (long value in mixedWhole)
                document.Add(new Int64Field("mixedWhole", value, stored: random.Next(2) == 0, boost: 1, storeDocValues: random.Next(2) == 0));

            // Without values to sort by, text can only be read back when it is stored.
            string[] mixedName = Some(1, Text);
            foreach (string value in mixedName)
            {
                bool sortable = random.Next(2) == 0;
                document.Add(new StringField("mixedName", value, stored: !sortable, boost: 1, storeDocValues: sortable));
            }

            var item = new Item(id, stones,
                Add(Some(1, Number), static value => new NumericField("number", value)),
                Add(Some(3, Number), static value => new NumericField("numbers", value)),
                mixedNumber,
                Add(Some(1, Number), static value => new StoredField("storedNumber", value)),
                Add(Some(1, Whole), static value => new Int64Field("whole", value)),
                Add(Some(3, Whole), static value => new Int64Field("wholes", value)),
                mixedWhole,
                Add(Some(1, Whole), static value => new StoredField("storedWhole", value)),
                Add(Some(1, Text), static value => new StringField("name", value)),
                Add(Some(3, Text), static value => new StringField("names", value)),
                mixedName,
                Add(Some(1, Text), static value => new StoredField("storedName", value)),
                Add(Some(1, Text), static value => new BinaryField("bytes", Encoding.UTF8.GetBytes(value))),
                Add(Some(2, () => (random.Next(-360, 361) / 2f, random.Next(-90, 91) / 1.5f)), static value => new GeoPointField("place", value.Item2, value.Item1)),
                Add(Some(2, () => (random.Next(-20, 20) / 4f, random.Next(-20, 20) / 4f)), static value => new XYPointField("spot", value.Item1, value.Item2)));
            _items.Add(id, item);
            return document;

            T[] Add<T>(T[] values, Func<T, IField> create)
            {
                foreach (T value in values)
                    document.Add(create(value));
                return values;
            }
        }
    }

    #endregion
}

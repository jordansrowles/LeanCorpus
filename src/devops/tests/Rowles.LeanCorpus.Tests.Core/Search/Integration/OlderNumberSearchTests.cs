using System.Globalization;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Searches for numbers in segments that lack some of today's files. Each of them has another place to find the
/// numbers, and must give the same answers as the plain list that the index was made from.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class OlderNumberSearchTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Documents = 400;

    #region Numbers

    [Theory(DisplayName = "Numbers: Every place that holds the numbers of a segment gives the same answers")]
    [InlineData("trees")]
    [InlineData("index files")]
    [InlineData("columns")]
    public void Ranges_FromEveryPlace_MatchTheReference(string place)
    {
        string path = Path.Combine(fixture.Path, "places-" + place.Replace(' ', '-'));
        var numbers = new (double? Price, long? Count, string Town)[Documents];
        var random = new Random(20261230); // NOSONAR: S2245, repeatable test data.
        for (int i = 0; i < Documents; i++)
        {
            // Whole numbers beyond the exact range of a double, so that a detour through one shows.
            numbers[i] = (random.Next(4) == 0 ? null : random.Next(-40, 40) / 4.0,
                random.Next(4) == 0 ? null : (1L << 53) + random.Next(-20, 20),
                random.Next(3) == 0 ? "leeds" : "york");
        }

        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
        {
            for (int i = 0; i < Documents; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", i.ToString(CultureInfo.InvariantCulture)));
                document.Add(new StringField("town", numbers[i].Town));
                if (numbers[i].Price is { } price)
                    document.Add(new NumericField("price", price, stored: false));
                if (numbers[i].Count is { } count)
                    document.Add(new Int64Field("count", count, stored: false));
                writer.AddDocument(document);
            }
            writer.Commit();
            for (int i = 0; i < Documents; i += 7)
                writer.DeleteDocuments(new TermQuery("id", i.ToString(CultureInfo.InvariantCulture)));
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(path);
        string[] missing = place switch { "trees" => [], "index files" => ["bkd", "bkdl"], _ => ["bkd", "bkdl", "num", "numl"] };
        foreach (string extension in missing)
            File.Delete(Assert.Single(Directory.GetFiles(path, "*." + extension)));

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal((place != "columns", place != "columns"), (reader.HasNumericIndex("price"), reader.HasInt64Index("count")));
        Assert.True(reader.HasNumericField("price"));
        Assert.True(reader.HasNumericField("count"));
        Assert.False(reader.HasNumericField("town"));
        // Without a tree nothing is known of a range before it is searched.
        Assert.Equal(place == "trees", reader.EstimateNumericRange("price", 100, 200) < Documents);
        Assert.Equal(place == "trees", reader.EstimateInt64Range("count", 0, 1) < Documents);

        long whole = 1L << 53;
        for (int width = 0; width <= 30; width += 3)
        {
            for (int start = -21; start <= 21; start += 7)
            {
                double from = start / 2.0, to = (start + width) / 2.0;
                long first = whole + start, last = whole + start + width;
                foreach (bool includeEnds in new[] { true, false })
                {
                    if (!includeEnds && width == 0)
                        continue;
                    Check(new RangeQuery("price", from, to, includeEnds, includeEnds),
                        document => document.Price is { } price && (includeEnds ? price >= from && price <= to : price > from && price < to));
                    Check(new Int64RangeQuery("count", first, last, includeEnds, includeEnds),
                        document => document.Count is { } count && (includeEnds ? count >= first && count <= last : count > first && count < last));
                }

                Assert.Equal(Live(document => document.Price >= from && document.Price <= to).Select(id => (id, numbers[id].Price!.Value)),
                    reader.GetNumericRange("price", from, to).Order());
                Assert.Equal(Live(document => document.Count >= first && document.Count <= last).Select(id => (id, numbers[id].Count!.Value)),
                    reader.GetInt64Range("count", first, last).Order());
            }

            if (place == "columns")
                continue;
            // No release has written a segment with neither, and only these files answer for a set.
            HashSet<double> prices = [.. Enumerable.Range(0, width).Select(static i => i * 0.75 - 5), 0.1];
            HashSet<long> counts = [.. Enumerable.Range(0, width).Select(i => whole - 15 + i * 2), 1];
            Check(new PointInSetQuery("price", prices), document => document.Price is { } price && prices.Contains(price));
            Check(new Int64PointInSetQuery("count", counts), document => document.Count is { } count && counts.Contains(count));
        }

        Assert.Empty(reader.GetNumericPointsInSet("price", new HashSet<double>()));
        Assert.Empty(reader.GetInt64PointsInSet("count", new HashSet<long>()));
        Assert.Empty(reader.GetNumericPointsInSet("town", new HashSet<double> { 1 }));
        Assert.Empty(reader.GetInt64PointsInSet("town", new HashSet<long> { 1 }));
        Assert.Empty(reader.GetNumericRange("town", double.MinValue, double.MaxValue));
        Assert.Empty(reader.GetInt64Range("town", long.MinValue, long.MaxValue));

        void Check(Query query, Func<(double? Price, long? Count, string Town), bool> matches)
        {
            Assert.Equal(Live(matches), Ids(query));
            // With another clause, a range can be answered by looking up the numbers of the documents that it finds.
            foreach (string town in new[] { "leeds", "york" })
            {
                Assert.Equal(Live(document => document.Town == town && matches(document)),
                    Ids(new BooleanQuery.Builder().Add(new TermQuery("town", town), Occur.Must).Add(query, Occur.Must).Build()));
                Assert.Equal(Live(document => document.Town == town && !matches(document)),
                    Ids(new BooleanQuery.Builder().Add(new TermQuery("town", town), Occur.Must).Add(query, Occur.MustNot).Build()));
            }
        }

        int[] Live(Func<(double? Price, long? Count, string Town), bool> matches)
            => [.. Enumerable.Range(0, Documents).Where(id => id % 7 != 0 && matches(numbers[id]))];

        int[] Ids(Query query)
            => [.. searcher.Search(query, Documents, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order()];
    }

    [Fact(DisplayName = "Numbers: A repeated whole number of an older segment is found by the value that was indexed")]
    public void OlderRepeatedNumber_IsNotReadFromTheColumn()
    {
        string path = Path.Combine(fixture.Path, "older-repeated");
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            for (int i = 0; i < 20; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("town", "leeds"));
                document.Add(new Int64Field("count", i));
                document.Add(new Int64Field("other", i));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(path);
        // Before 4.3 the last value of a repeated field was the only one searched, and could be missing from the column.
        string tree = Assert.Single(Directory.GetFiles(path, "*.bkdl"));
        Int64BKDWriter.Write(tree, new Dictionary<string, List<(long, int)>>
        {
            ["count"] = [.. Enumerable.Range(0, 20).Select(static i => (i == 5 ? 1000L : i, i))],
            ["other"] = [.. Enumerable.Range(0, 20).Select(static i => ((long)i, i))],
        });

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.False(reader.TryGetInt64RangeColumn("count", out _));
        Assert.True(reader.TryGetInt64RangeColumn("other", out _));
        Assert.Equal([5], Ids("count", 1000, 1000));
        Assert.Empty(Ids("count", 5, 5));
        Assert.Equal([5], Ids("other", 5, 5));

        int[] Ids(string field, long first, long last)
        {
            var both = new BooleanQuery.Builder().Add(new TermQuery("town", "leeds"), Occur.Must)
                .Add(new Int64RangeQuery(field, first, last), Occur.Must).Build();
            int[] alone = [.. searcher.Search(new Int64RangeQuery(field, first, last), 20, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId)];
            Assert.Equal(alone, searcher.Search(both, 20, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId));
            return alone;
        }
    }

    #endregion

    #region Which fields and documents have a value

    [Theory(DisplayName = "Numbers: A field is numeric when any file of the segment holds its numbers")]
    [InlineData("price", "num", "dvn", "dsn")]
    [InlineData("count", "numl", "dvnl", "dsnl")]
    public void NumericField_IsFoundInEachFile(string field, params string[] extensions)
    {
        string path = Path.Combine(fixture.Path, "kinds-" + field);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var document = new LeanDocument();
            document.Add(new NumericField("price", 1.5));
            document.Add(new NumericField("price", 2.5));
            document.Add(new Int64Field("count", 1));
            document.Add(new Int64Field("count", 2));
            writer.AddDocument(document);
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(path);

        foreach (string extension in extensions)
        {
            using (var searcher = new IndexSearcher(directory))
                Assert.True(Assert.Single(searcher.GetSegmentReaders()).HasNumericField(field), $"Not found before removing .{extension}.");
            File.Delete(Assert.Single(Directory.GetFiles(path, "*." + extension)));
        }

        using var last = new IndexSearcher(directory);
        Assert.False(Assert.Single(last.GetSegmentReaders()).HasNumericField(field));
    }

    [Fact(DisplayName = "Field exists: Each kind of field is found in exactly the documents that have it")]
    public void FieldExists_ForEachKind()
    {
        string path = Path.Combine(fixture.Path, "exists");
        var schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet }
            .Add(new FieldMapping("indexed", FieldType.Numeric) { Usage = FieldUsage.None });
        // Not stored where that is possible, so that only the kind itself can answer.
        (string Name, Func<IField> Create)[] kinds =
        [
            ("text", static () => new TextField("text", "a canal boat", stored: false)),
            ("price", static () => new NumericField("price", 0, stored: false)),
            ("count", static () => new Int64Field("count", 0, stored: false)),
            ("town", static () => new StringField("town", "Leeds", stored: false)),
            ("raw", static () => new BinaryField("raw", new byte[] { 1 })),
            ("place", static () => new VectorField("place", new float[] { 0.5f, 1 })),
            ("note", static () => new StoredField("note", "only stored")),
            ("indexed", static () => new NumericField("indexed", 3, stored: false)),
        ];
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = schema }))
        {
            for (int i = 0; i < 64; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", i.ToString(CultureInfo.InvariantCulture)));
                for (int kind = 0; kind < kinds.Length; kind++)
                {
                    if (Has(i, kind))
                        document.Add(kinds[kind].Create());
                }
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        for (int kind = 0; kind < kinds.Length; kind++)
        {
            var found = searcher.Search(new FieldExistsQuery(kinds[kind].Name), 64, TestContext.Current.CancellationToken);
            Assert.Equal(Enumerable.Range(0, 64).Where(i => Has(i, kind)), found.ScoreDocs.Select(static hit => hit.DocId).Order());
        }
        Assert.Equal(0, searcher.Search(new FieldExistsQuery("absent"), 64, TestContext.Current.CancellationToken).TotalHits);

        // The kinds are spread differently, and no kind is in every document.
        static bool Has(int document, int kind) => (document * 31 + kind * 7) % 11 < kind + 1;
    }

    #endregion
}

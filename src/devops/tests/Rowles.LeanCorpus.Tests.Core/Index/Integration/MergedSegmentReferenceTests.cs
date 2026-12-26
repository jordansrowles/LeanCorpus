using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A merged segment must hold what one segment holds when the documents that are left are written to it directly. Everything
/// that a segment can return is compared, for every field and document.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class MergedSegmentReferenceTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] Words = ["wye", "usk", "tawe", "tywi", "severn", "teifi", "dee"];

    public static MatrixTheoryData<string, int> Layouts => new(["plain", "sorted", "blocks"], [1, 2, 3, 4]);

    [Theory(DisplayName = "Merge: A merged segment holds what a directly written one holds")]
    [MemberData(nameof(Layouts))]
    public void Merged_EqualsDirect(string layout, int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        using var mergedDirectory = NewDirectory($"merged-{layout}-{seed}");
        using var directDirectory = NewDirectory($"direct-{layout}-{seed}");
        using (var merged = new IndexWriter(mergedDirectory, Config(layout)))
        using (var direct = new IndexWriter(directDirectory, Config(layout)))
        {
            int id = 0;
            for (int segment = 0; segment < 5; segment++)
            {
                // Some fields are missing from whole segments, so columns start late, end early or have gaps.
                int fields = random.Next();
                var deleted = new List<int>();
                for (int i = random.Next(1, 25); i > 0; i--)
                {
                    int size = layout == "blocks" ? random.Next(2, 5) : 1;
                    LeanDocument[] documents = [.. Enumerable.Range(id, size).Select(number => Document(number, fields, random))];
                    bool delete = random.Next(4) == 0;
                    if (delete)
                        deleted.Add(id + size - 1);
                    id += size;
                    Add(merged, documents);
                    if (!delete)
                        Add(direct, documents);
                }

                merged.Commit();
                foreach (int number in deleted)
                    merged.DeleteDocuments(new TermQuery("id", $"{number}"));
            }

            Assert.Equal(5, merged.ForceMerge(1));
            direct.Commit();
        }

        string[] expected = Describe(directDirectory);
        Assert.True(expected.Length > 1_000, $"Only {expected.Length} facts are compared.");
        Assert.Equal(expected, Describe(mergedDirectory));
    }

    private static void Add(IndexWriter writer, LeanDocument[] documents)
    {
        if (documents.Length > 1)
            writer.AddDocumentBlock(documents);
        else
            writer.AddDocument(documents[0]);
    }

    private static LeanDocument Document(int id, int fields, Random random)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{id}"));
        document.Add(new NumericField("rank", random.Next(12)));
        int next = 0;
        // Field kinds with none, one or several values, with and without doc values.
        Some(() => new NumericField("price", Number()), 1);
        Some(() => new NumericField("prices", Number()), 3);
        Some(() => new NumericField("indexed price", Number(), stored: false, 1f, storeDocValues: false), 1);
        Some(() => new NumericField("indexed prices", Number(), stored: false, 1f, storeDocValues: false), 3);
        Some(() => new Int64Field("count", random.NextInt64(long.MinValue, long.MaxValue)), 1);
        Some(() => new Int64Field("counts", random.Next(-3, 4)), 3);
        Some(() => new Int64Field("indexed count", random.Next(9), stored: false, 1f, storeDocValues: false), 1);
        Some(() => new Int64Field("indexed counts", random.Next(9), stored: false, 1f, storeDocValues: false), 3);
        Some(() => new StringField("river", Word()), 1);
        Some(() => new StringField("rivers", Word(), stored: false), 3);
        Some(() => new StringField("heavy river", Word(), stored: true, boost: 2.5f), 1);
        Some(() => new StringField("indexed river", Word(), stored: false, 1f, storeDocValues: false), 1);
        Some(() => new TextField("body", string.Join(' ', Enumerable.Range(0, random.Next(0, 30)).Select(_ => Word()))), 2);
        Some(() => new TextField("title", $"{Word()} {Word()}", stored: true, boost: 3f), 1);
        Some(() => new BinaryField("photo", Bytes()), 2);
        Some(() => new GeoPointField("place", random.Next(-90, 91), random.Next(-180, 181)), 2);
        Some(() => new VectorField("vector", new[] { 1f, random.Next(9), random.Next(9), random.Next(9) }), 1);
        return document;

        void Some(Func<IField> create, int most)
        {
            if ((fields >> next++ & 1) == 0)
                return;
            for (int i = random.Next(most + 1); i > 0; i--)
                document.Add(create());
        }

        string Word() => Words[random.Next(Words.Length)];
        double Number() => random.Next(10) == 0 ? double.NegativeInfinity : random.Next(-50, 50) / 4.0;
        byte[] Bytes()
        {
            byte[] bytes = new byte[random.Next(6)];
            random.NextBytes(bytes);
            return bytes;
        }
    }

    private static string[] Describe(MMapDirectory directory)
    {
        using var searcher = new IndexSearcher(directory);
        SegmentReader reader = Assert.Single(searcher.GetSegmentReaders());
        var facts = new List<string>();
        string[] fields = [.. reader.Info.FieldNames.Order(StringComparer.Ordinal)];
        Fact("documents", reader.MaxDoc, reader.Info.LiveDocCount, string.Join(',', fields));
        foreach (string field in fields)
        {
            Fact(field, "columns", reader.HasNumericDocValues(field), reader.HasInt64DocValues(field), reader.HasSortedDocValues(field),
                reader.HasSortedSetDocValues(field), reader.HasSortedNumericDocValues(field), reader.HasSortedInt64DocValues(field),
                reader.HasBinaryDocValues(field), reader.HasNumericIndex(field), reader.HasInt64Index(field),
                reader.HasNumericCompanionPoints(field), reader.HasInt64CompanionPoints(field), reader.HasNaNAmongRepeatedNumbers(field),
                reader.HasSingleValuesOutsideSet(field));
            Fact(field, "terms", Join(reader.GetSortedDocValueTerms(field)), Join(reader.GetSortedSetDocValueTerms(field)));
            Points("range", reader.GetNumericRange(field, double.NegativeInfinity, double.PositiveInfinity));
            Points("part", reader.GetNumericRange(field, -3, 7.5));
            Points("set", reader.GetNumericPointsInSet(field, new HashSet<double> { -1, 0.25, 4 }));
            Points("whole range", reader.GetInt64Range(field, long.MinValue, long.MaxValue));
            Points("whole part", reader.GetInt64Range(field, -1, 2));
            Points("whole set", reader.GetInt64PointsInSet(field, new HashSet<long> { -1, 0, 4 }));

            void Points<T>(string kind, List<(int DocId, T Value)> points) => Fact(field, kind, Join(points.Order()));
        }

        foreach (var (term, _) in reader.GetTermsWithPrefix(""))
        {
            Fact(term, reader.GetDocFreqByQualified(term), reader.GetCollectionFrequency(term));
            using var postings = reader.GetPostingsEnumWithPositions(term);
            while (postings.MoveNext())
            {
                // The length weight of a document without the field is never used, and is not compared.
                Fact(term, postings.DocId, postings.Freq, reader.GetNorm(postings.DocId, term[..term.IndexOf('\0')]),
                    Join(postings.GetCurrentPositions().ToArray()));
            }
        }

        ParentBitSet? parents = reader.GetParentBitSet();
        for (int doc = 0; doc < reader.MaxDoc; doc++)
        {
            Fact(doc, "live", reader.IsLive(doc), parents?.IsParent(doc));
            foreach (var (field, values) in reader.GetStoredFields(doc).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                Fact(doc, field, "stored", Join(values));
            foreach (var (field, values) in reader.GetStoredBinaryFields(doc).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                Fact(doc, field, "stored bytes", Join(values.Select(Convert.ToHexString)));
            foreach (var (field, entries) in (reader.GetTermVectors(doc) ?? []).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                foreach (var entry in entries.OrderBy(static entry => entry.Term, StringComparer.Ordinal))
                    Fact(doc, field, "vector", entry.Term, entry.Freq, Join(entry.Positions), Join(entry.StartOffsets), Join(entry.EndOffsets));
            }

            foreach (string field in fields)
            {
                Fact(doc, field, "length", reader.GetFieldBoost(doc, field), reader.GetFieldLength(doc, field),
                    reader.HasFieldValue(field, doc));
                // The search tree answers for a single value when there is one, so the columns are read by themselves too.
                if (reader.TryGetNumericDocValues(field, out var column) && column.TryGetValue(doc, out double inColumn))
                    Fact(doc, field, "number in the column", inColumn);
                if (reader.TryGetInt64RangeColumn(field, out var wholeColumn) && wholeColumn.TryGetValue(doc, out long wholeInColumn))
                    Fact(doc, field, "whole number in the column", wholeInColumn);
                if (reader.TryGetNumericValue(field, doc, out double number))
                    Fact(doc, field, "number", number);
                if (reader.TryGetInt64Value(field, doc, out long whole))
                    Fact(doc, field, "whole number", whole);
                if (reader.TryGetSortedDocValue(field, doc, out string text))
                    Fact(doc, field, "text", text);
                if (reader.TryGetSortedSetDocValues(field, doc, out var texts))
                    Fact(doc, field, "texts", Join(texts));
                if (reader.TryGetSortedNumericDocValues(field, doc, out var numbers))
                    Fact(doc, field, "numbers", Join(numbers));
                if (reader.TryGetSortedInt64DocValues(field, doc, out var wholes))
                    Fact(doc, field, "whole numbers", Join(wholes));
                if (reader.TryGetBinaryDocValues(field, doc, out var bytes))
                    Fact(doc, field, "bytes", Join(bytes.Select(Convert.ToHexString)));
                if (reader.GetVector(field, doc) is { } vector)
                    Fact(doc, field, "vector", Join(vector));
            }
        }

        return [.. facts];

        void Fact(params object?[] parts) => facts.Add(Join(parts));
    }

    private static string Join<T>(IEnumerable<T>? values)
        => values is null ? "-" : string.Join('|', values.Select(static value => FormattableString.Invariant($"{value}")));

    private MMapDirectory NewDirectory(string name)
    {
        string path = Path.Combine(fixture.Path, name);
        Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }

    private static IndexWriterConfig Config(string layout) => new()
    {
        MergePolicy = NoMergePolicy.Instance,
        DurableCommits = false,
        StoreTermVectors = true,
        IndexSort = layout == "sorted" ? new IndexSort(SortField.Numeric("rank")) : null,
    };
}

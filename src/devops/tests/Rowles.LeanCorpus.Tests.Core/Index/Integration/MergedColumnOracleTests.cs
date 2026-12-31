using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Merges random segments and compares every column with a plain list of what was added. The list knows nothing about
/// segments: a document is found by its key, whatever its number has become.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergedColumnOracleTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly double[] s_oddNumbers =
        [double.NaN, 0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, double.MinValue, double.Epsilon];
    private static readonly long[] s_oddIntegers = [long.MinValue, long.MaxValue, 0, -1, 1];
    private static readonly string[] s_towns = ["Leeds", "Ely", "York", "Bath", "Truro", "Wells", "", "Åby", "\U0001F600", "\uFFFD"];

    private sealed record Entry(string Key, double[] Numbers, long[] Integers, string[] Towns, byte[][] Bytes, float Boost);

    [Theory(DisplayName = "Merged columns: every document keeps the values that were added")]
    [InlineData(1, 400, false)]
    [InlineData(2, 400, true)]
    [InlineData(3, 30, false)]
    [InlineData(4, 1500, true)]
    [InlineData(5, 1500, false)]
    public void Merging_KeepsEveryValue(int seed, int documentsPerSegment, bool sorted)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string path = Path.Combine(fixture.Path, $"columns_{seed}");
        Directory.CreateDirectory(path);
        var kept = new Dictionary<string, Entry>(StringComparer.Ordinal);
        Dictionary<string, float> norms;
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DurableCommits = false,
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = 100_000,
            Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet },
            IndexSort = sorted ? new IndexSort(SortField.Numeric("order")) : null,
        }))
        {
            for (int segment = 0; segment < 4; segment++)
            {
                // The third segment has none of the columns, and few documents of the second have any.
                double share = segment switch { 1 => 0.1, 2 => 0, _ => 0.8 };
                for (int i = 0; i < documentsPerSegment; i++)
                {
                    var entry = CreateEntry(random, kept.Count, share);
                    kept.Add(entry.Key, entry);
                    writer.AddDocument(CreateDocument(entry, random));
                }

                writer.Commit();
            }

            foreach (string key in kept.Keys.Where(_ => random.Next(5) == 0).ToArray())
            {
                writer.DeleteDocuments(new TermQuery("key", key));
                kept.Remove(key);
            }

            writer.Commit();
            norms = NormsByKey(directory);
            // Twice, so that the second merge reads what the first has written.
            writer.ForceMerge(2);
            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(kept.Count, reader.MaxDoc);
        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            string key = KeyOf(reader, docId);
            AssertValues(kept[key], reader, docId);
            Assert.Equal(norms[key], reader.GetNorm(docId, "body"));
        }

        CheckRanges(searcher, reader, kept.Values, random);
    }

    /// <summary>The norms before merging, which depend on the length of each text.</summary>
    private static Dictionary<string, float> NormsByKey(MMapDirectory directory)
    {
        using var searcher = new IndexSearcher(directory);
        var norms = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var reader in searcher.GetSegmentReaders())
        {
            for (int docId = 0; docId < reader.MaxDoc; docId++)
                norms[KeyOf(reader, docId)] = reader.GetNorm(docId, "body");
        }

        Assert.True(norms.Values.Distinct().Count() > 3);
        return norms;
    }

    private static void AssertValues(Entry entry, SegmentReader reader, int docId)
    {
        Assert.Equal(entry.Numbers.Length > 0, reader.TryGetNumericValue("number", docId, out double number));
        Assert.Equal(entry.Integers.Length > 0, reader.TryGetInt64Value("integer", docId, out long integer));
        if (entry.Numbers.Length > 0)
            Assert.Equal(Bits(entry.Numbers[^1]), Bits(number));
        if (entry.Integers.Length > 0)
            Assert.Equal(entry.Integers[^1], integer);

        // The number can also come from another file, so the column itself is asked too.
        Assert.True(reader.TryGetNumericDocValuesPresence("number", out var present));
        Assert.Equal(entry.Numbers.Length > 0, present is null || present.Contains(docId));

        reader.TryGetSortedNumericDocValues("number", docId, out var numbers);
        Assert.Equal(entry.Numbers.Select(Bits).Order(), (numbers ?? []).Select(Bits).Order());
        Assert.All((numbers ?? []).Zip((numbers ?? []).Skip(1)), static pair => Assert.True(pair.First.CompareTo(pair.Second) <= 0));
        reader.TryGetSortedInt64DocValues("integer", docId, out var integers);
        Assert.Equal(entry.Integers.Order(), integers ?? []);
        reader.TryGetSortedSetDocValues("town", docId, out var towns);
        Assert.Equal(entry.Towns.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), towns ?? []);
        reader.TryGetBinaryDocValues("bytes", docId, out var bytes);
        Assert.Equal(entry.Bytes.Select(Convert.ToHexString), (bytes ?? []).Select(Convert.ToHexString));
        Assert.Equal(entry.Boost, reader.GetFieldBoost(docId, "body"));
    }

    /// <summary>Range searches read the trees, which are written apart from the columns.</summary>
    private static void CheckRanges(IndexSearcher searcher, SegmentReader reader, IReadOnlyCollection<Entry> kept, Random random)
    {
        for (int round = 0; round < 25; round++)
        {
            double low = random.NextDouble() * 1000 - 500, high = low + random.NextDouble() * 400;
            Assert.Equal(
                kept.Where(entry => entry.Numbers.Any(value => value >= low && value <= high)).Select(static entry => entry.Key).Order(StringComparer.Ordinal),
                Keys(searcher, reader, new RangeQuery("number", low, high)));
            long from = random.NextInt64(-500, 500), to = from + random.NextInt64(400);
            Assert.Equal(
                kept.Where(entry => entry.Integers.Any(value => value >= from && value <= to)).Select(static entry => entry.Key).Order(StringComparer.Ordinal),
                Keys(searcher, reader, new Int64RangeQuery("integer", from, to)));
        }
    }

    private static string[] Keys(IndexSearcher searcher, SegmentReader reader, Query query)
        => [.. searcher.Search(query, 10_000).ScoreDocs
            .Select(hit => KeyOf(reader, hit.DocId))
            .Order(StringComparer.Ordinal)];

    private static string KeyOf(SegmentReader reader, int docId)
    {
        Assert.True(reader.TryGetSortedSetDocValues("key", docId, out var values));
        return Assert.Single(values);
    }

    private static long Bits(double value) => BitConverter.DoubleToInt64Bits(value);

    private static Entry CreateEntry(Random random, int number, double share)
    {
        int Count(int most) => random.NextDouble() < share ? random.Next(1, most) : 0;
        return new Entry(
            "k" + number.ToString(CultureInfo.InvariantCulture),
            [.. Enumerable.Range(0, Count(5)).Select(_ => random.Next(10) == 0
                ? s_oddNumbers[random.Next(s_oddNumbers.Length)] : random.Next(3) == 0 ? random.Next(9) : random.NextDouble() * 1000 - 500)],
            [.. Enumerable.Range(0, Count(5)).Select(_ => random.Next(10) == 0
                ? s_oddIntegers[random.Next(s_oddIntegers.Length)] : random.NextInt64(-500, 500))],
            [.. Enumerable.Range(0, Count(6)).Select(_ => s_towns[random.Next(s_towns.Length)])],
            [.. Enumerable.Range(0, Count(4)).Select(_ => RandomBytes(random))],
            random.Next(3) == 0 ? random.Next(1, 8) / 2f : 1f);
    }

    private static byte[] RandomBytes(Random random)
    {
        var bytes = new byte[random.Next(30)];
        random.NextBytes(bytes);
        return bytes;
    }

    private static LeanDocument CreateDocument(Entry entry, Random random)
    {
        var document = new LeanDocument();
        document.Add(new StringField("key", entry.Key));
        document.Add(new NumericField("order", random.Next(100_000)));
        document.Add(new TextField("body", string.Join(' ', Enumerable.Repeat("cathedral", random.Next(1, 30))), stored: false, entry.Boost));
        foreach (double value in entry.Numbers)
            document.Add(new NumericField("number", value));
        foreach (long value in entry.Integers)
            document.Add(new Int64Field("integer", value));
        foreach (string town in entry.Towns)
            document.Add(new StringField("town", town));
        foreach (byte[] value in entry.Bytes)
            document.Add(new BinaryField("bytes", value));
        return document;
    }
}

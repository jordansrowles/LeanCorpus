using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Tests.Core.Fixtures;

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

        string[] expected = IndexDescription.OfOneSegment(directDirectory);
        Assert.True(expected.Length > 1_000, $"Only {expected.Length} facts are compared.");
        Assert.Equal(expected, IndexDescription.OfOneSegment(mergedDirectory));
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
        Some(() => new NumericField("indexed price", Number(), stored: false), 1);
        Some(() => new NumericField("indexed prices", Number(), stored: false), 3);
        Some(() => new Int64Field("count", random.NextInt64(long.MinValue, long.MaxValue)), 1);
        Some(() => new Int64Field("counts", random.Next(-3, 4)), 3);
        Some(() => new Int64Field("indexed count", random.Next(9), stored: false), 1);
        Some(() => new Int64Field("indexed counts", random.Next(9), stored: false), 3);
        Some(() => new StringField("river", Word()), 1);
        Some(() => new StringField("rivers", Word(), stored: false), 3);
        Some(() => new StringField("heavy river", Word(), stored: true, boost: 2.5f), 1);
        Some(() => new StringField("indexed river", Word(), stored: false), 1);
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
        Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet }
            .Add(new FieldMapping("indexed price", FieldType.Numeric))
            .Add(new FieldMapping("indexed prices", FieldType.Numeric))
            .Add(new FieldMapping("indexed count", FieldType.Int64))
            .Add(new FieldMapping("indexed counts", FieldType.Int64))
            .Add(new FieldMapping("indexed river", FieldType.String)),
        IndexSort = layout == "sorted" ? new IndexSort(SortField.Numeric("rank")) : null,
    };
}

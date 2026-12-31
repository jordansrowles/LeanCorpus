using System.Buffers;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Indexer.Postings;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>The writer decides when to flush from a running total of what its buffers hold.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class BufferMemoryTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "Buffer memory: One thread never buffers more than its buffers can address")]
    [InlineData(0, 1_945)]
    [InlineData(1, 1)]
    [InlineData(1_945, 1_945)]
    [InlineData(1_946, 1_945)]
    [InlineData(double.PositiveInfinity, 1_945)]
    public void PerThreadLimit_StaysWithinTheAddresses(double setting, int megabytes)
    {
        long limit = DwptManager.PerThreadLimit(new IndexWriterConfig { RamPerThreadHardLimitMB = setting });

        Assert.Equal(megabytes * 1024L * 1024, limit);
        Assert.InRange(limit, 1, int.MaxValue - 64L * 1024 * 1024);
    }

    internal static readonly Dictionary<string, Func<int, IField>> s_fields = new(StringComparer.Ordinal)
    {
        ["text, few words"] = static i => new TextField("field", "one two three four", stored: false),
        ["text, new words"] = static i => new TextField("field", $"w{i} x{i} y{i} z{i}", stored: false),
        ["text, stored"] = static i => new TextField("field", $"one two three four {i} " + new string('a', 200)),
        ["string"] = static i => new StringField("field", $"value {i}", stored: false),
        ["string, stored"] = static i => new StringField("field", $"value {i}"),
        ["number"] = static i => new NumericField("field", i, stored: false),
        ["number, stored"] = static i => new NumericField("field", i),
        ["long"] = static i => new Int64Field("field", i, stored: false),
        ["stored"] = static i => new StoredField("field", $"value {i}"),
        ["binary"] = static i => new BinaryField("field", new byte[100]),
        ["address"] = static i => new InetAddressField("field", new System.Net.IPAddress(i)),
        ["vector"] = static i => new VectorField("other vector", new float[32]),
        ["geo point"] = static i => new GeoPointField("place", i % 90, i % 180),
        ["xy point"] = static i => new XYPointField("point", i, i),
        ["xy shape"] = static i => new XYShapeField("shape", new XYRectangle(i, i, i + 1, i + 1)),
    };

    public static TheoryData<string> Kinds => [.. s_fields.Keys];

    [Theory(DisplayName = "Buffer Memory: The running total equals the buffers after every operation")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RunningTotal_EqualsTheBuffers(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        using var directory = NewDirectory();
        var config = new IndexWriterConfig
        {
            DurableCommits = false, MergePolicy = NoMergePolicy.Instance, MaxTokensPerDocument = 50, TokenBudgetPolicy = TokenBudgetPolicy.Reject
        };
        using var writer = new IndexWriter(directory, config);
        AssertTotal(writer, "open");
        for (int step = 0; step < 300; step++)
        {
            int operation = random.Next(10);
            switch (operation)
            {
                case 0:
                    writer.AddDocumentBlock([Any(random), Any(random), Any(random)]);
                    break;
                case 1:
                    writer.AddDocumentsConcurrent([.. Enumerable.Range(0, 20).Select(_ => Any(random))]);
                    break;
                case 2:
                    writer.UpdateDocument("field", "one", Any(random));
                    break;
                case 3:
                    // Refused after its shape has been prepared in a counted buffer.
                    LeanDocument refused = Document(s_fields["xy shape"](step), new VectorField("vector", new float[32 + 1]));
                    if (step % 2 == 0)
                        Assert.Throws<ArgumentException>(() => writer.AddDocument(refused));
                    else
                        Assert.Throws<ArgumentException>(() => writer.AddDocumentBlock([Any(random), refused]));
                    break;
                case 4:
                    Assert.Throws<TokenBudgetExceededException>(() => writer.AddDocument(Document(
                        s_fields["xy shape"](step), new TextField("field", string.Join(' ', Enumerable.Repeat("long", 60))))));
                    break;
                case 5 when random.Next(4) == 0:
                    writer.Commit();
                    break;
                default:
                    writer.AddDocument(Any(random));
                    break;
            }
            AssertTotal(writer, $"step {step}, operation {operation}");
        }
        writer.Commit();
        AssertTotal(writer, "last commit");
        Assert.Equal(0, writer.PendingFlushBytes);
    }

    [Theory(DisplayName = "Buffer Memory: The shared limit causes flushes for every field type")]
    [MemberData(nameof(Kinds))]
    public void SharedLimit_CausesFlushes(string kind)
    {
        const int limit = 1024 * 1024;
        using var directory = NewDirectory();
        var config = new IndexWriterConfig
        {
            RamBufferSizeMB = 1, RamPerThreadHardLimitMB = 0, MaxBufferedDocs = 0, DurableCommits = false, MergePolicy = NoMergePolicy.Instance
        };
        using var writer = new IndexWriter(directory, config);
        long counted = 0;
        long largest = 0;
        for (int i = 0; i < 200_000 && counted < 3 * limit; i++)
        {
            long before = writer.ActiveDwptBytes;
            // One type is added in blocks only, which must check the limit as well.
            if (kind == "string" || i % 50 == 0)
                writer.AddDocumentBlock([Document(s_fields[kind](i)), Document(s_fields[kind](i))]);
            else
                writer.AddDocument(Document(s_fields[kind](i)));
            counted += Math.Max(0, writer.ActiveDwptBytes - before);
            largest = Math.Max(largest, writer.ActiveDwptBytes + writer.PendingFlushBytes);
        }
        Assert.True(counted >= 3 * limit, $"Only {counted} bytes were counted.");
        // Buffers grow by doubling, so one document can pass the limit by a buffer.
        Assert.InRange(largest, limit / 2, 3 * limit);
        writer.Commit();
        Assert.True(Directory.GetFiles(directory.DirectoryPath, "*.seg").Length >= 3);
    }

    [Theory(DisplayName = "Buffer Memory: Columns count every place they have")]
    [InlineData("string")]
    [InlineData("number")]
    [InlineData("long")]
    public void SparseColumns_CountEveryPlace(string kind)
    {
        const int documents = 2_048;
        const int fields = 128;
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            IndexingConcurrency = 1, RamBufferSizeMB = 256, MaxBufferedDocs = 0, DurableCommits = false, MergePolicy = NoMergePolicy.Instance,
            Schema = FieldUsageSchemas.SortAndFacet
        });
        for (int i = 1; i < documents; i++)
            writer.AddDocument(new LeanDocument());
        long before = writer.ActiveDwptBytes;

        writer.AddDocument(Document([.. Enumerable.Range(0, fields).Select(i => (IField)(kind switch
        {
            "string" => new StringField($"field{i}", "x", stored: false),
            "number" => new NumericField($"field{i}", i, stored: false),
            _ => new Int64Field($"field{i}", i, stored: false)
        }))]));

        // A column of numbers only has places for the documents with a value.
        int least = kind == "string" ? documents * fields * 8 : 4 * fields * (sizeof(int) + sizeof(long));
        Assert.InRange(writer.ActiveDwptBytes - before, least, least * 3);
        AssertTotal(writer, kind);
        writer.Commit();
    }

    private static void AssertTotal(IndexWriter writer, string when)
        => Assert.Equal((when, writer.DwptPool!.Sum(static buffer => buffer.EstimatedRamBytes)), (when, writer.ActiveDwptBytes));

    private static LeanDocument Any(Random random)
    {
        string kind = s_fields.Keys.ElementAt(random.Next(s_fields.Count));
        // One name for each type: a field has one meaning in an index.
        return Document(new VectorField("vector", new float[32]), s_fields[kind](random.Next(1_000)));
    }

    private static LeanDocument Document(params IField[] fields)
    {
        var document = new LeanDocument();
        foreach (IField field in fields)
            document.Add(field);
        return document;
    }

    private MMapDirectory NewDirectory()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }
}

/// <summary>Nothing else may run while memory is measured.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MeasuredMemoryCollection
{
    public const string Name = "Measured memory";
}

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Collection(MeasuredMemoryCollection.Name)]
public sealed class MeasuredBufferMemoryTests
{
    public static TheoryData<string> Kinds => [.. BufferMemoryTests.s_fields.Keys];

    [Theory(DisplayName = "Buffer Memory: What is counted is what the buffers hold")]
    [MemberData(nameof(Kinds))]
    public void CountedBytes_AreTheMemoryHeld(string kind)
    {
        Fill(kind, 10); // Loads and compiles what the measurement needs.
        // Memory of earlier tests can be freed while one is measured. That only makes the result smaller, so the
        // largest ones are right, and the second largest of five leaves room for one that is too large.
        double[] parts = [Measure(kind), Measure(kind), Measure(kind), Measure(kind), Measure(kind)];
        Array.Sort(parts);
        Assert.InRange(parts[3], 0.9, 1.1);
    }

    private static double Measure(string kind)
    {
        long before = GC.GetTotalMemory(forceFullCollection: true);
        var buffer = Fill(kind, 40_000);
        long held = GC.GetTotalMemory(forceFullCollection: true) - before;
        return (double)held / buffer.EstimatedRamBytes;
    }

    private static DocumentsWriterPerThread Fill(string kind, int documents)
    {
        var buffer = new DocumentsWriterPerThread(
            new StandardAnalyser(), [], new IndexWriterConfig(), new NoPool<PostingTermState>(), new NoPool<byte>(), new NoPool<byte>());
        for (int i = 0; i < documents; i++)
        {
            var document = new LeanDocument();
            document.Add(BufferMemoryTests.s_fields[kind](i));
            buffer.AddDocument(document);
        }
        return buffer;
    }

    /// <summary>Keeps nothing, so that arrays given back are not measured.</summary>
    private sealed class NoPool<T> : ArrayPool<T>
    {
        public override T[] Rent(int minimumLength) => new T[minimumLength];

        public override void Return(T[] array, bool clearArray = false) { }
    }
}

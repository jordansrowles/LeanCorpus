using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Fields = System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<Rowles.LeanCorpus.Codecs.StoredFields.StoredFieldValue>>;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>A merge copies whole compressed blocks of stored fields where it can, and single documents elsewhere.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class StoredFieldsCopyTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int BlockSize = 16;
    private static readonly string[] Names = ["id", "title", "body", "price", "photo", "tag"];

    [Theory(DisplayName = "Stored Fields: Copied documents are those of the sources, whatever their blocks and fields")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Copy_KeepsEveryDocument(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        FieldCompressionPolicy[] policies = [FieldCompressionPolicy.Deflate, FieldCompressionPolicy.Deflate, FieldCompressionPolicy.None];
        int[] sizes = [BlockSize, BlockSize, 5, 40];
        var sources = new List<(Fields[] Documents, StoredFieldsReader Reader)>();
        try
        {
            for (int source = 0; source < 5; source++)
            {
                // Some sources number the same fields differently, and some lack a few.
                string[] names = source % 2 == 0 ? Names : [.. Names.OrderBy(_ => random.Next()).Take(random.Next(1, Names.Length))];
                var documents = Enumerable.Range(0, random.Next(1, 400)).Select(_ => RandomDocument(random, names)).ToArray();
                sources.Add((documents, Write(documents, sizes[random.Next(sizes.Length)], policies[random.Next(policies.Length)])));
            }

            // Runs of documents, with some left out and some taken in turn from each source, as in a sorted index.
            var order = new List<(int Source, int Document)>();
            for (int source = 0; source < sources.Count; source++)
            {
                int dropped = random.Next(3) switch { 0 => 0, 1 => 40, _ => 4 };
                for (int document = 0; document < sources[source].Documents.Length; document++)
                {
                    if (dropped == 0 || random.Next(dropped) != 0)
                        order.Add((source, document));
                }
            }

            if (seed % 4 == 0)
                order = [.. order.OrderBy(static entry => entry.Document)];

            using var copy = Copy([.. sources.Select(static source => source.Reader)], order);
            Assert.Equal(order.Count, copy.DocCount);
            Assert.Equal(FieldCompressionPolicy.Deflate, copy.Compression);
            Assert.Equal(BlockSize, copy.BlockSize);
            for (int document = 0; document < order.Count; document++)
                AssertSame(sources[order[document].Source].Documents[order[document].Document], copy.ReadDocumentValues(document));
        }
        finally
        {
            foreach (var source in sources)
                source.Reader.Dispose();
        }
    }

    [Fact(DisplayName = "Stored Fields: Whole blocks are copied without decompressing them")]
    public void Copy_DoesNotDecompressWholeBlocks()
    {
        using var first = Write(Documents(BlockSize * 10), BlockSize);
        using var second = Write(Documents(BlockSize * 10), BlockSize);
        // Leaves out one document of the second source, so one block of its ten has to be read.
        var order = Enumerable.Range(0, 160).Select(static document => (0, document))
            .Concat(Enumerable.Range(0, 160).Where(static document => document != 100).Select(static document => (1, document))).ToList();
        using var copy = Copy([first, second], order);

        Assert.Equal(319, copy.DocCount);
        Assert.Equal(0, first.DecompressionCount);
        Assert.Equal(1, second.DecompressionCount);
        Assert.Equal("101", copy.ReadDocument(260)["id"][0]);
    }

    [Theory(DisplayName = "Stored Fields: Blocks that differ from what the writer would write are written again")]
    [InlineData(BlockSize, FieldCompressionPolicy.None)]
    [InlineData(4, FieldCompressionPolicy.Deflate)]
    [InlineData(64, FieldCompressionPolicy.Deflate)]
    public void Copy_AppliesTheWritersSettings(int blockSize, FieldCompressionPolicy compression)
    {
        using var source = Write(Documents(320), blockSize, compression);
        using var copy = Copy([source], [.. Enumerable.Range(0, 320).Select(static document => (0, document))]);

        Assert.Equal(320 / blockSize, source.DecompressionCount);
        Assert.Equal([.. Enumerable.Repeat(BlockSize, 20)], BlockSizes(copy));
    }

    [Fact(DisplayName = "Stored Fields: A large block with more documents than the writer allows is written again")]
    public void Copy_SplitsBlocksWithTooManyDocuments()
    {
        string body = new('w', 16_000);
        var documents = Enumerable.Range(0, 80).Select(number => new Fields { ["body"] = [StoredFieldValue.FromString($"{number} {body}")] }).ToArray();
        using var source = Write(documents, blockSize: 40);
        Assert.Equal([40, 40], BlockSizes(source));
        using var copy = Copy([source], [.. Enumerable.Range(0, 80).Select(static document => (0, document))]);
        Assert.Equal([.. Enumerable.Repeat(BlockSize, 5)], BlockSizes(copy));
    }

    [Fact(DisplayName = "Stored Fields: Copying many small files leaves few short blocks, however often it is repeated")]
    public void Copy_LeavesFewShortBlocks()
    {
        var sources = Enumerable.Range(0, 60).Select(_ => Write(Documents((BlockSize * 6) + 5), BlockSize)).ToArray();
        for (int round = 0; round < 3; round++)
        {
            var order = sources.SelectMany(static (reader, source) => Enumerable.Range(0, reader.DocCount).Select(document => (source, document))).ToList();
            var copy = Copy(sources, order);
            int copied = sources.Sum(static source => source.BlockCount - source.DecompressionCount);
            foreach (var source in sources)
                source.Dispose();
            sources = [copy];

            int[] sizes = BlockSizes(copy);
            Assert.Equal(60 * ((BlockSize * 6) + 5), sizes.Sum());
            // One in 32, the first, and the last block of the file.
            Assert.InRange(sizes.Count(static size => size < BlockSize), 1, 2 + (sizes.Length / 32));
            Assert.True(copied > 20, $"Only {copied} blocks were copied whole in round {round}.");
        }

        sources[0].Dispose();
    }

    [Fact(DisplayName = "Stored Fields: Documents over the block target are copied, also with other field numbers")]
    public void Copy_KeepsVeryLargeDocuments()
    {
        Fields Large(string id) => new() { ["body"] = [StoredFieldValue.FromString(new string('x', 1_200_000))], ["id"] = [StoredFieldValue.FromString(id)] };
        Fields Small(string id) => new() { ["id"] = [StoredFieldValue.FromString(id)] };
        Fields[] a = [Small("0"), Large("1"), Small("2")], b = [Large("3"), Small("4")];
        using var first = Write(a, BlockSize);
        using var second = Write(b, BlockSize);
        using var copy = Copy([first, second], [(0, 0), (0, 1), (0, 2), (1, 0), (1, 1)]);

        Fields[] expected = [.. a, .. b];
        for (int document = 0; document < expected.Length; document++)
            AssertSame(expected[document], copy.ReadDocumentValues(document));
        Assert.Equal([1, 1, 1, 1, 1], BlockSizes(copy));
    }

    private static Fields[] Documents(int count) => [.. Enumerable.Range(0, count).Select(static number => new Fields
    {
        ["id"] = [StoredFieldValue.FromString(number.ToString(System.Globalization.CultureInfo.InvariantCulture))],
        ["body"] = [StoredFieldValue.FromString("A walk from Whitby to Robin Hood's Bay")]
    })];

    private static Fields RandomDocument(Random random, string[] names)
    {
        var document = new Fields();
        foreach (string name in names.OrderBy(_ => random.Next()).Take(random.Next(names.Length + 1)))
        {
            document[name] = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(4) switch
            {
                0 => StoredFieldValue.FromLong(random.NextInt64()),
                1 => StoredFieldValue.FromBinary(BitConverter.GetBytes(random.NextInt64()).AsSpan(0, random.Next(9))),
                2 when random.Next(100) == 0 => StoredFieldValue.FromString(new string('é', random.Next(400_000))),
                _ => StoredFieldValue.FromString(string.Concat(Enumerable.Repeat("Ynys Môn ", random.Next(20))))
            })];
        }

        return document;
    }

    private StoredFieldsReader Write(Fields[] documents, int blockSize, FieldCompressionPolicy compression = FieldCompressionPolicy.Deflate)
    {
        string path = NewPath();
        StoredFieldsWriter.Write(path + ".fdt", path + ".fdx", documents.Length, document => documents[document], blockSize, compression);
        return StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
    }

    private StoredFieldsReader Copy(StoredFieldsReader[] sources, List<(int Source, int Document)> order)
    {
        string path = NewPath();
        using (var writer = new StoredFieldsStreamWriter(path + ".fdt", path + ".fdx", BlockSize))
        {
            for (int document = 0; document < order.Count;)
            {
                var (source, first) = order[document];
                int available = 1;
                while (document + available < order.Count && order[document + available] == (source, first + available))
                    available++;
                document += writer.CopyDocuments(sources[source], first, available);
            }
        }

        return StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
    }

    private static int[] BlockSizes(StoredFieldsReader reader)
    {
        var sizes = new List<int>();
        for (int document = 0; document < reader.DocCount; document += sizes[^1])
        {
            Assert.True(reader.TryFindBlockStartingAt(document, out _, out int count));
            sizes.Add(count);
        }

        return [.. sizes];
    }

    private static void AssertSame(Fields expected, Fields actual)
    {
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var (name, values) in expected)
        {
            Assert.Equal(
                values.Select(static value => (value.Kind, value.StringValue, value.LongValue, Convert.ToHexString(value.BinaryValue ?? []))),
                actual[name].Select(static value => (value.Kind, value.StringValue, value.LongValue, Convert.ToHexString(value.BinaryValue ?? []))));
        }
    }

    private string NewPath() => Path.Combine(fixture.Path, $"copy-{Guid.NewGuid():N}");
}

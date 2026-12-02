using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Stored-fields block cache: a byte budget is the only bound, a cyclic working set that fits the
/// budget is served without decompressing again, and concurrent misses share one decompression.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class StoredFieldsBlockCacheTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public StoredFieldsBlockCacheTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Stored Fields Cache: Cyclic Working Set Above Eight Blocks Is Served From Cache")]
    public void CyclicWorkingSetAboveEightBlocks_IsServedFromCache()
    {
        const int Blocks = 32;
        using var reader = Open("cyclic", documents: Blocks, payloadBytes: 64);

        for (int pass = 0; pass < 3; pass++)
        {
            for (int docId = 0; docId < Blocks; docId++)
                Assert.Equal(Value(docId, 64), reader.ReadDocumentValues(docId)["body"][0].StringValue);
        }

        Assert.Equal(Blocks, reader.DecompressionCount);
        Assert.Equal(Blocks, reader.CachedBlockCount);
    }

    [Fact(DisplayName = "Stored Fields Cache: Retained Bytes Never Exceed The Budget")]
    public void RetainedBytes_NeverExceedBudget()
    {
        // About 64 KiB per block: the budget holds roughly 256 of the 400 blocks.
        const int Blocks = 400;
        const int Payload = 64 * 1024;
        using var reader = Open("budget", documents: Blocks, payloadBytes: Payload);

        for (int docId = 0; docId < Blocks; docId++)
        {
            Assert.Equal(Value(docId, Payload), reader.ReadDocumentValues(docId)["body"][0].StringValue);
            Assert.True(reader.CachedBytes <= StoredFieldsReader.MaxCachedBytes,
                $"Cache retained {reader.CachedBytes} bytes after document {docId}.");
        }

        Assert.True(reader.CachedBlockCount > 8);
        Assert.True(reader.CachedBlockCount < Blocks);
        Assert.True(reader.CachedBytes > StoredFieldsReader.MaxCachedBytes - 2 * Payload);
    }

    [Fact(DisplayName = "Stored Fields Cache: Concurrent Misses On One Block Decompress Once")]
    public async Task ConcurrentMissesOnOneBlock_DecompressOnce()
    {
        const int Readers = 8;
        using var reader = Open("single-flight", documents: 64, payloadBytes: 4096, blockSize: 64);
        using var start = new Barrier(Readers);

        var reads = Enumerable.Range(0, Readers).Select(i => Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait(TestContext.Current.CancellationToken);
                int docId = i * 7 % 64;
                return (docId, reader.ReadDocumentValues(docId)["body"][0].StringValue);
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        foreach (var (docId, value) in await Task.WhenAll(reads))
            Assert.Equal(Value(docId, 4096), value);
        Assert.Equal(1, reader.DecompressionCount);
    }

    [Fact(DisplayName = "Stored Fields Cache: Concurrent Readers Under Eviction Return Exact Values")]
    public async Task ConcurrentReadersUnderEviction_ReturnExactValues()
    {
        const int Documents = 600;
        const int Payload = 32 * 1024;
        using var reader = Open("eviction", documents: Documents, payloadBytes: Payload, blockSize: 2);

        var reads = Enumerable.Range(0, Environment.ProcessorCount * 2).Select(worker => Task.Run(() =>
        {
            var random = new Random(worker); // NOSONAR S2245: deterministic test access pattern
            for (int i = 0; i < 400; i++)
            {
                int docId = random.Next(Documents);
                Assert.Equal(Value(docId, Payload), reader.ReadDocumentValues(docId)["body"][0].StringValue);
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        await Task.WhenAll(reads);
        Assert.True(reader.CachedBytes <= StoredFieldsReader.MaxCachedBytes);
    }

    private StoredFieldsReader Open(string name, int documents, int payloadBytes, int blockSize = 1)
    {
        string path = Path.Combine(_fixture.Path, $"sf-cache-{name}-{Guid.NewGuid():N}");
        var docs = Enumerable.Range(0, documents)
            .Select(docId => new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["body"] = [Value(docId, payloadBytes)],
            })
            .ToList();
        StoredFieldsWriter.Write(
            path + ".fdt",
            path + ".fdx",
            docs,
            blockSize: blockSize,
            compression: FieldCompressionPolicy.Deflate,
            catalog: CodecCatalog.Default);
        return StoredFieldsReader.Open(path + ".fdt", path + ".fdx", CodecCatalog.Default);
    }

    private static string Value(int docId, int length)
    {
        string prefix = $"doc-{docId}:";
        return prefix + new string((char)('a' + docId % 26), Math.Max(0, length - prefix.Length));
    }
}

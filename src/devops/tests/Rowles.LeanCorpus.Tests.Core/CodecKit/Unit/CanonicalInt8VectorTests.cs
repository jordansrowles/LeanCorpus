using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class CanonicalInt8VectorTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public CanonicalInt8VectorTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task HistoricalCanonicalReader_CopiesRawRowsWithoutAllocatingPerCandidate()
    {
        const int docCount = 5;
        const int dimension = 129;
        string path = Path.Combine(_fixture.Path, $"{Guid.NewGuid():N}_historical_canonical.vq");
        HistoricalBbqVectorFixtures.CopyOsq(
            path, docCount, dimension, "WriteAndRead_V3BodyHasLockedArraysAndPreservesCanonicalRows");

        using var reader = QuantisedVectorReader.Open(path);
        Assert.Equal(QuantisedVectorStorageKind.BbqOsqCanonicalInt8, reader.StorageKind);
        Span<float> decoded = stackalloc float[dimension];
        Span<byte> record = stackalloc byte[CanonicalInt8VectorMetadata.Size + dimension];
        var rows = new HashSet<string>();
        for (int docId = 0; docId < docCount; docId++)
        {
            CanonicalInt8VectorMetadata metadata = reader.GetCanonicalMetadata(docId);
            ReadOnlySpan<byte> codes = reader.GetCanonicalCodes(docId);
            reader.CopyCanonicalRecordTo(docId, record);
            reader.ReadVector(docId, decoded);

            Assert.Equal(codes.ToArray(), record[CanonicalInt8VectorMetadata.Size..].ToArray());
            if (reader.HasVector(docId))
                Assert.True(rows.Add(Convert.ToHexString(record)), $"Document {docId} has another document's row.");
            else
                Assert.All(record.ToArray(), static value => Assert.Equal(0, value));
            Assert.Equal(codes.ToArray().Sum(static code => (int)code), metadata.SumOfCodes);
            for (int index = 0; index < dimension; index++)
                Assert.Equal((float)((double)metadata.Offset + (double)metadata.Scale * codes[index]), decoded[index]);
        }

        Assert.True(rows.Count > 1);

        // Warm the exact measured path, including the allocation counter, on the
        // same dedicated thread. Keep the runner and task setup outside the sample.
        long allocated = await Task.Factory.StartNew(() =>
        {
            _ = MeasureBatch(reader);
            return MeasureBatch(reader);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.Equal(0, allocated);

        static long MeasureBatch(QuantisedVectorReader source)
        {
            Span<float> vector = stackalloc float[dimension];
            Span<byte> row = stackalloc byte[CanonicalInt8VectorMetadata.Size + dimension];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int iteration = 0; iteration < 256; iteration++)
            {
                source.ReadVector(0, vector);
                source.CopyCanonicalRecordTo(0, row);
                _ = source.GetCanonicalMetadata(0);
                _ = source.GetCanonicalCodes(0).Length;
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}

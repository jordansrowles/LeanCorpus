using Rowles.LeanCorpus.Benchmarks.Compression;
using Rowles.LeanCorpus.Codecs.StoredFields;

namespace Rowles.DataForge.Tests.Workloads;

public sealed class StoredFieldBenchmarkTests
{
    public static TheoryData<string> CodecNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var (name, _) in ExperimentalCodecs.All)
                data.Add(name);
            return data;
        }
    }

    public static TheoryData<string> DatasetNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var name in StoredFieldWorkload.DatasetNames)
                data.Add(name);
            return data;
        }
    }

    [Fact]
    public void Experimental_codecs_use_non_shipping_policy_bytes()
    {
        ExperimentalCodecs.RegisterAll();
        var shipping = Enum.GetValues<FieldCompressionPolicy>().Select(static policy => (byte)policy).ToHashSet();
        foreach (var (name, policyByte) in ExperimentalCodecs.All)
        {
            Assert.True(CompressionCodecRegistry.TryGet(policyByte, out var codec), name);
            Assert.Equal(policyByte, codec!.PolicyByte);
            if (!Enum.IsDefined(typeof(FieldCompressionPolicy), name))
                Assert.DoesNotContain(policyByte, shipping);
        }

#if NET11_0_OR_GREATER
        Assert.Contains(ExperimentalCodecs.All, static codec => codec.Name == "Bcl-Zstandard-L3");
#else
        Assert.DoesNotContain(ExperimentalCodecs.All, static codec => codec.Name.StartsWith("Bcl-", StringComparison.Ordinal));
#endif
    }

    [Theory]
    [MemberData(nameof(CodecNames))]
    public void Every_codec_round_trips_real_blocks_of_every_size(string codec)
    {
        ExperimentalCodecs.RegisterAll();
        var instance = CompressionCodecRegistry.Get((FieldCompressionPolicy)ExperimentalCodecs.PolicyByteFor(codec));
        foreach (var selection in new[] { "all", "small" })
        {
            foreach (var block in RealBlockCodecBenchmarks.Sample("multilingual", selection))
                Assert.Equal(block, instance.Decompress(instance.Compress(block), block.Length));
        }
    }

    [Theory]
    [MemberData(nameof(DatasetNames))]
    public void Recorded_blocks_cover_every_stored_value(string dataset)
    {
        var blocks = StoredFieldWorkload.RawBlocks(dataset);
        var documents = StoredFieldWorkload.GetDataset(dataset).Documents;
        Assert.Equal(StoredFieldWorkload.DocumentCount, documents.Length);
        long valueBytes = documents.Sum(static document =>
            document.Fields.Sum(static field => (long)System.Text.Encoding.UTF8.GetByteCount(field.Value)));
        Assert.True(blocks.Sum(static block => (long)block.Length) >= valueBytes);
        Assert.Equal(RealBlockCodecBenchmarks.SampleBlocks, RealBlockCodecBenchmarks.Sample(dataset, "small").Length);
    }

    [Theory]
    [MemberData(nameof(DatasetNames))]
    public void Every_policy_codec_decodes_the_same_stored_values(string dataset)
    {
        var baseline = StoredFieldWorkload.VerifiedPreflight(dataset, "None");
        Assert.True(baseline.StoredBytes >= baseline.RawStoredBytes);
        foreach (var codec in StoredFieldBenchmarkConfig.PolicyCodecs)
        {
            var preflight = StoredFieldWorkload.VerifiedPreflight(dataset, codec);
            Assert.Equal(baseline.SemanticSha256, preflight.SemanticSha256);
            Assert.Equal(StoredFieldWorkload.DocumentCount, preflight.Documents);
        }

        Assert.True(StoredFieldWorkload.Preflight(dataset, "Deflate").StoredBytes < baseline.StoredBytes);
    }

    [Fact]
    public void Multi_segment_indexes_merge_without_changing_stored_values()
    {
        var unmerged = StoredFieldWorkload.VerifiedPreflight("search", "Lz4", StoredFieldMergeBenchmarks.SourceSegments);
        Assert.Equal(StoredFieldMergeBenchmarks.SourceSegments, unmerged.Segments);
        Assert.Equal(StoredFieldWorkload.Preflight("search", "None").SemanticSha256, unmerged.SemanticSha256);
        Assert.True(StoredFieldMergeBenchmarks.MergedStoredBytes("search", "Lz4") > 0);
    }

    [Fact]
    public void Retrieval_streams_are_reproducible_and_in_range()
    {
        foreach (var access in new[] { "uniform", "zipf" })
        {
            var first = StoredFieldRetrievalBenchmarks.DocIdStream(access, StoredFieldWorkload.DocumentCount);
            Assert.Equal(first, StoredFieldRetrievalBenchmarks.DocIdStream(access, StoredFieldWorkload.DocumentCount));
            Assert.Equal(StoredFieldRetrievalBenchmarks.Fetches, first.Length);
            Assert.All(first, static id => Assert.InRange(id, 0, StoredFieldWorkload.DocumentCount - 1));
        }

        var zipf = StoredFieldRetrievalBenchmarks.DocIdStream("zipf", StoredFieldWorkload.DocumentCount);
        var uniform = StoredFieldRetrievalBenchmarks.DocIdStream("uniform", StoredFieldWorkload.DocumentCount);
        Assert.True(zipf.Distinct().Count() < uniform.Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => StoredFieldRetrievalBenchmarks.DocIdStream("typo", 10));
    }
}

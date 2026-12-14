using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Chaos;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;

[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class CodecChaosTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    [FsCheck.Xunit.Property(MaxTest = 100)]
    public void SegmentedInt64ReplaysShrunkBitFlips(byte[] choices)
    {
        // FsCheck shrinks the array and its elements. Each byte selects one bit
        // of the eight-byte value, so every smaller plan remains executable.
        var steps = choices.Take(64).Select(value =>
            new ByteMutation(MutationKind.FlipBit, 1 + value % 8, 1, [(byte)((value / 8) % 8)])).ToArray();
        var plan = new ChaosReplayEnvelope(1, new("Int64LE", "body", "bit-flips"), steps, [1, 3, 6]);
        long expected = 0;
        foreach (var step in steps)
            expected ^= 1L << (8 * (step.Offset - 1) + step.Payload[0]);
        string json = plan.Serialise();
        var sequence = ChaosReplayEnvelope.Parse(json).ReplaySequence(new byte[9], new());
        var reader = new SequenceReader<byte>(sequence);
        reader.Advance(1);
        long actual = Codec.Int64LE.Decode(ref reader, new CodecContext(CodecOptions.Default, CodecRegistry.Default));
        Assert.True(actual == expected && reader.End, json);
    }

    [Fact]
    public void EveryMutationReplaysExactly()
    {
        byte[] source = [1, 2, 3];
        byte[][] expected = [[1], [1, 3, 3], [1, 9, 3], [1, 3], [1, 9, 2, 3], [1, 2, 2, 3], [1, 2, 3, 9]];
        var ids = new HashSet<ChaosCaseId>();
        foreach (var kind in Enum.GetValues<MutationKind>())
        {
            var id = new ChaosCaseId("bytes", "body", kind.ToString());
            Assert.True(ids.Add(id));
            var step = new ByteMutation(kind, kind == MutationKind.Append ? 3 : 1, 1,
                kind == MutationKind.FlipBit ? [0] : [9]);
            var replay = new ChaosReplayEnvelope(1, id, [step], [1]);
            string json = replay.Serialise();
            var restored = ChaosReplayEnvelope.Parse(json);
            Assert.Equal(json, restored.Serialise());
            Assert.Equal(expected[(int)kind], restored.Replay(source, new()));
        }
        Assert.Throws<InvalidDataException>(() => new ByteMutation(MutationKind.Insert, 0, 0, [1]).Apply(source, 3));
        Assert.Equal(new byte[] { 1, 2, 3 }, source);
    }

    [Fact]
    public void TruncationLeavesReaderAtItsOriginalPosition()
    {
        Check(Codec.Int32LE, 42);
        Check(Codec.Int64LE, long.MaxValue);
        Check(Codec.VarInt32, int.MaxValue);
        Check(Codec.VarUInt32, uint.MaxValue);
        Check(Codec.VarInt64, long.MaxValue);
        Check(Codec.Float32LE, 0.25f);
        Check(Codec.Float64LE, 0.125);
        Check(Codec.Utf8String(4), "test");
        Check(Codec.BytesOwned(3), new byte[] { 1, 2, 3 });
        Check(Codec.Optional(Codec.Utf8String(4), Codec.Bool), "test");
        Check(Codec.Int32LE.Repeat(2), (IReadOnlyList<int>)[1, 2]);
        Check(Codec.Record<byte>().Field("value", v => v, Codec.UInt8).Build<byte>(v => v), (byte)42);
        Check(Codec.Choice<byte, byte>(Codec.UInt8, Codec.Case<byte, byte>((byte)42, "answer", Codec.UInt8)), (byte)42);
        Check(Codec.LengthPrefixed(Codec.VarUInt32, Codec.Utf8StringRemaining(), TrailingDataPolicy.Allow), "text");
        Check(Codec.FixedFrame(4, Codec.Int32LE, FramePadding.Exact, TrailingDataPolicy.Allow), 42);
        Check(Codec.WithChecksum(Codec.Int32LE, ChecksumAlgorithms.Crc32, ChecksumPlacement.Header), 42);
        Check(Codec.WithCompression(Codec.BytesOwned(3)), new byte[] { 1, 2, 3 });
    }

    private static void Check<T>(ICodec<T> codec, T value)
    {
        byte[] encoded = Codec.EncodeToArray(codec, value);
        foreach (bool segmented in new[] { false, true })
        for (int length = 0; length < encoded.Length; length++)
        {
            byte[] input = [0x42, .. encoded.AsSpan(0, length)];
            var replay = new ChaosReplayEnvelope(1, new(typeof(T).Name, "body", "truncation"), [],
                segmented ? Enumerable.Range(1, length).ToArray() : []);
            var reader = new SequenceReader<byte>(replay.ReplaySequence(input, new()));
            var original = reader.Sequence;
            reader.Advance(1);
            try
            {
                codec.Decode(ref reader, new CodecContext(CodecOptions.Default, CodecRegistry.Default));
                Assert.Fail($"Accepted a truncated {codec.GetType().Name} at {length}/{encoded.Length}.");
            }
            catch (CodecException)
            {
                Assert.Equal(1L, reader.Consumed);
                Assert.Equal(original.Start, reader.Sequence.Start);
                Assert.Equal(original.End, reader.Sequence.End);
                Assert.Equal(input[1..], reader.UnreadSequence.ToArray());
            }
        }
    }

    private static readonly byte[][] FrameBodies = [[], [42], [1, 2, 3, 4]];

    [Fact]
    public void ReplayCataloguedFrame()
    {
        string? source = Environment.GetEnvironmentVariable("CHAOS_FRAME_REPLAY_FILE");
        if (string.IsNullOrWhiteSpace(source))
        {
            var file = CodecCatalog.Default.Files.First(item => item.CurrentFormatVersion.HasValue);
            var example = FramePlan(file, 1, "magic", new(MutationKind.FlipBit, 0, 1, [0]));
            ReplayFrame(example.Serialise());
            var stale = example with { Id = example.Id with { Region = "unknown" } };
            Assert.Throws<InvalidDataException>(() => ReplayFrame(stale.Serialise()));
            return;
        }

        using var stream = File.OpenRead(source);
        if (stream.Length is 0 or > 65536)
            throw new InvalidDataException("Expected a frame replay of at most 64 KiB.");
        using var reader = new StreamReader(stream);
        ReplayFrame(reader.ReadToEnd());
    }

    private static ChaosReplayEnvelope FramePlan(CodecFileDescriptor file, int bodyLength, string region, ByteMutation mutation)
        => new(1, new(file.FormatId, region, $"v{file.CurrentFormatVersion}-{bodyLength}-{mutation.Kind}"), [mutation], []);

    private void ReplayFrame(string json)
    {
        var replay = ChaosReplayEnvelope.Parse(json);
        var file = CodecCatalog.Default.Files.SingleOrDefault(item => item.FormatId == replay.Id.Format);
        if (file?.CurrentFormatVersion is not int version)
            throw new InvalidDataException("Unknown or externally framed replay target.");

        // Reconstruct the fixture from the catalogue. The replay never supplies a write path.
        string path = Path.Combine(fixture.Path, "frame-replay.bin");
        foreach (var body in FrameBodies)
        {
            CodecFileWriter.WriteAtomically(path, file.FormatId, version, false, output => output.WriteBytes(body));
            byte[] bytes = File.ReadAllBytes(path);
            foreach (var (region, mutation) in FrameMutations(bytes.Length, body.Length))
            {
                var candidate = FramePlan(file, body.Length, region, mutation);
                if (candidate.Id != replay.Id || candidate.Serialise() != replay.Serialise())
                    continue;
                AssertFrameRejected(path, file, bytes, replay);
                return;
            }
        }
        throw new InvalidDataException("The frame version, fixture or mutation no longer matches the replay.");
    }

    private static void AssertFrameRejected(string path, CodecFileDescriptor file, byte[] bytes, ChaosReplayEnvelope plan)
    {
        File.WriteAllBytes(path, plan.Replay(bytes, new(MaximumBytes: 1024)));
        Assert.Throws<CodecFileException>(() =>
        {
            using var input = new IndexInput(path);
            using var session = CodecFileReader.Open(input, file);
            session.ValidateChecksum();
        });
    }

    [Fact]
    public void EveryCataloguedFrameRejectsCorruption()
    {
        var remaining = new HashSet<string>(StringComparer.Ordinal)
        {
            "leancorpus.term-dictionary.data",
            "leancorpus.postings.data",
            "leancorpus.norms.data",
            "leancorpus.field-lengths.data",
            "leancorpus.stored-fields.data",
            "leancorpus.stored-fields.index",
            "leancorpus.term-vectors.data",
            "leancorpus.term-vectors.index",
            "leancorpus.doc-values.numeric",
            "leancorpus.doc-values.sorted",
            "leancorpus.doc-values.sorted-set",
            "leancorpus.doc-values.sorted-numeric",
            "leancorpus.doc-values.binary",
            "leancorpus.doc-values.int64",
            "leancorpus.doc-values.int64-sorted-numeric",
            "leancorpus.doc-values.shape",
            "leancorpus.numeric-structures.bkd",
            "leancorpus.numeric-structures.int64-bkd",
            "leancorpus.numeric-structures.packed-bkd",
            "leancorpus.numeric-structures.numeric-index",
            "leancorpus.numeric-structures.int64-numeric-index",
            "leancorpus.vectors.float32",
            "leancorpus.vectors.quantised",
            "leancorpus.vectors.hnsw",
            "leancorpus.vectors.graph",
            "leancorpus.deletes.live-docs",
            "leancorpus.deletes.parent-bitset",
            "leancorpus.segment-store.metadata",
            "leancorpus.segment-store.statistics",
            "leancorpus.segment-store.compound",
            "leancorpus.segment-store.commit",
            "leancorpus.segment-store.commit-statistics",
            "leancorpus.segment-store.migration-state",
        };
        Directory.CreateDirectory(fixture.Path);
        foreach (var file in CodecCatalog.Default.Files)
        {
            Assert.True(remaining.Remove(file.FormatId), file.FormatId);
            if (file.CurrentFormatVersion is not int version)
            {
                // Commit and segment metadata are externally framed, and compound files are containers.
                Assert.StartsWith("leancorpus.segment-store.", file.FormatId);
                Assert.Equal(CodecAccessKind.External, file.AccessKind);
                continue;
            }

            string path = Path.Combine(fixture.Path, file.FormatId);
            foreach (byte[] body in FrameBodies)
            {
                CodecFileWriter.WriteAtomically(path, file.FormatId, version, false, output => output.WriteBytes(body));
                var bytes = File.ReadAllBytes(path);
                using (var input = new IndexInput(path))
                using (var session = CodecFileReader.Open(input, file))
                {
                    session.ValidateChecksum();
                    Assert.Equal(body, session.ReadBody());
                }

                foreach (var (region, mutation) in FrameMutations(bytes.Length, body.Length))
                {
                    var plan = FramePlan(file, body.Length, region, mutation);
                    try
                    {
                        AssertFrameRejected(path, file, bytes, plan);
                    }
                    catch
                    {
                        TestContext.Current.AddAttachment("Frame replay", plan.Serialise());
                        throw;
                    }
                }
                File.Delete(path);
            }
        }
        Assert.Empty(remaining);
    }

    private static IEnumerable<(string Region, ByteMutation Mutation)> FrameMutations(int size, int bodyLength)
    {
        (string Name, int Offset)[] regions =
        [
            ("magic", 0), ("frame-version", 4), ("identifier-length", 5), ("format-version", 9),
            ("flags", 10), ("checksum-algorithm", 14), ("reserved", 15), ("identifier", 16),
            ("body-length", size - 16), ("checksum", size - 1)
        ];
        foreach (var region in regions)
            yield return (region.Name, new(MutationKind.FlipBit, region.Offset, 1, [0]));

        yield return ("trailer", new(MutationKind.Truncate, size - 1, 1, []));
        yield return ("trailer", new(MutationKind.Append, size, 0, [255]));
        yield return ("magic", new(MutationKind.Overwrite, 0, 4, [0, 0, 0, 0]));
        if (bodyLength == 0)
            yield break;
        int start = size - 16 - bodyLength;
        yield return ("body", new(MutationKind.FlipBit, start, 1, [0]));
        yield return ("body", new(MutationKind.Insert, start, 0, [42]));
        yield return ("body", new(MutationKind.Delete, start, 1, []));
        yield return ("body", new(MutationKind.Duplicate, start, 1, []));
    }
}

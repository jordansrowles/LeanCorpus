using System.Buffers;
using System.Reflection;
using FsCheck;
using FsCheck.Fluent;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Chaos;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;

[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class CodecChaosTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    #region Replay format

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
        long actual = Codec.Int64LE.Decode(ref reader, Context());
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
            var replay = new ChaosReplayEnvelope(1, id, [step], [1]) { Input = ChaosInputIdentity.Of(source) };
            string json = replay.Serialise();
            var restored = ChaosReplayEnvelope.Parse(json);
            Assert.Equal(json, restored.Serialise());
            Assert.Equal(expected[(int)kind], restored.Replay(source, new()));
        }
        Assert.Throws<InvalidDataException>(() => new ByteMutation(MutationKind.Insert, 0, 0, [1]).Apply(source, 3));
        Assert.Equal(new byte[] { 1, 2, 3 }, source);
    }

    [Fact]
    public void StaleMalformedAndUntrustedReplaysFailLoudly()
    {
        byte[] input = [1, 2, 3];
        var valid = new ChaosReplayEnvelope(1, new("bytes", "body", "flip"), [new(MutationKind.FlipBit, 1, 1, [0])], [])
        {
            Input = ChaosInputIdentity.Of(input),
            TargetVersion = 3,
            Commands = ["Add(1)", "Commit()"],
            Io = new(4, [new("Write", "PartialWrite", ".tmp", RelativePath: "nested/file.tmp")])
        };
        string json = valid.Serialise();
        Assert.Equal(json, ChaosReplayEnvelope.Parse(json).Serialise());
        Assert.Contains("\"Kind\":\"FlipBit\"", json, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse("{"));
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse("null"));
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse((valid with { Version = 2 }).Serialise()));
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse((valid with { Id = new("", "body", "flip") }).Serialise()));
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse(json.Replace("\"FlipBit\"", "\"Explode\"", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => valid.Replay([1, 2, 4], new()));

        var limits = new ChaosExecutionLimits(MaximumBytes: 16, MaximumSteps: 2, MaximumCommands: 1);
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse(json, limits));
        var huge = valid with { Commands = null, Steps = [new(MutationKind.Insert, 1, 0, new byte[17])] };
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse(huge.Serialise(), limits));
        var grow = valid with { Commands = null, Input = null, Steps = [new(MutationKind.Duplicate, 0, 3, []), new(MutationKind.Duplicate, 0, 6, [])] };
        Assert.Throws<InvalidDataException>(() => grow.Replay(new byte[3], new(MaximumBytes: 8)));
        Assert.Throws<InvalidDataException>(() => valid.Replay(new byte[17], limits));

        foreach (string escape in new[] { "../outside", "/rooted", "a/../../b", "C:\\outside", "a//b", "." })
        {
            var escaping = valid with { Io = new(null, [new("Delete", "Fail", "", RelativePath: escape)]) };
            Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse(escaping.Serialise()));
        }

        string previous = Environment.GetEnvironmentVariable(ChaosReplayFile.Variable) ?? "";
        Assert.True(string.IsNullOrEmpty(previous) || Path.IsPathFullyQualified(previous));
    }

    #endregion

    #region Atomicity gate

    [Fact]
    public void EveryRegisteredCodecFamilyHasAnAtomicityCase()
    {
        var covered = AtomicityCases().Select(item => item.Member).ToHashSet(StringComparer.Ordinal);
        var families = typeof(Codec).GetMembers(BindingFlags.Public | BindingFlags.Static)
            .Where(member => ReturnType(member) is { } type && ProducesCodec(type))
            .Select(member => member.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(families);
        Assert.Empty(families.Except(covered).Order(StringComparer.Ordinal));
        Assert.Empty(covered.Except(families).Order(StringComparer.Ordinal));

        static Type? ReturnType(MemberInfo member) => member switch
        {
            MethodInfo method when !method.IsSpecialName => method.ReturnType,
            PropertyInfo property => property.PropertyType,
            _ => null
        };

        static bool ProducesCodec(Type type) =>
            type.Name == "RecordBuilder`1" || IsCodec(type) || type.GetInterfaces().Any(IsCodec);

        static bool IsCodec(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ICodec<>);
    }

    [Fact]
    public void EveryMutationPreservesReaderAtomicityAcrossSegmentations()
    {
        var failures = new List<string>();
        var outcomes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in AtomicityCases())
        {
            byte[] input = [0x42, .. item.Encoded];
            var clean = item.Run(ChaosReplayEnvelope.Split(input, []));
            Assert.True(clean.Outcome == CodecOutcome.Decoded && clean.Consumed == input.Length,
                $"{item.Name} did not round trip: {clean.Outcome}, consumed {clean.Consumed}/{input.Length}.");

            foreach (var mutation in Mutations(input.Length))
            foreach (int[] segments in Segmentations(input.Length, mutation))
            {
                var replay = Plan(item, input, mutation, segments);
                byte[] bytes;
                try { bytes = replay.Replay(input, new()); }
                catch (InvalidDataException) { continue; }
                if (bytes.Length < 1 || segments.Any(end => end > bytes.Length))
                    continue;
                var result = item.Run(ChaosReplayEnvelope.Split(bytes, segments));
                outcomes[$"{item.Name} {result.Outcome}"] = outcomes.GetValueOrDefault($"{item.Name} {result.Outcome}") + 1;
                if (result.Failure is not null)
                    failures.Add($"{result.Failure} {replay.Serialise()}");
            }
        }

        if (failures.Count > 0)
        {
            // One replay per family and outcome, so a truncated list cannot hide a second family.
            var distinct = failures.GroupBy(failure => failure[..failure.IndexOf(" {", StringComparison.Ordinal)])
                .Select(group => $"{group.Count()} x {group.First()}");
            TestContext.Current.AddAttachment("Codec replays", string.Join(Environment.NewLine, distinct));
            TestContext.Current.AddAttachment("Codec outcomes", string.Join(Environment.NewLine, outcomes.Select(pair => $"{pair.Key}: {pair.Value}")));
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine,
            failures.Select(failure => failure[..failure.IndexOf(" {", StringComparison.Ordinal)]).Distinct()));
        // Each family must reach at least one structured failure, otherwise the gate proves nothing.
        foreach (var item in AtomicityCases())
            Assert.Contains(outcomes.Keys, key => key.StartsWith(item.Name + " ", StringComparison.Ordinal) && !key.EndsWith(" Decoded", StringComparison.Ordinal));
    }

    [Fact]
    public void GeneratedPlansKeepAtomicityAndShrinkSemantically()
    {
        var cases = AtomicityCases().Where(item => item.Name is "Int64LE" or "VarUInt64" or "Utf8String" or "LengthPrefixed" or "WithChecksum").ToArray();
        Assert.Equal(5, cases.Length);
        var generator =
            from index in Gen.Choose(0, cases.Length - 1)
            let item = cases[index]
            let size = item.Encoded.Length + 1
            from count in Gen.Choose(1, 4)
            from steps in Gen.ListOf(Step(size), count)
            from segments in Gen.SubListOf(Enumerable.Range(1, size - 1))
            select Plan(item, [0x42, .. item.Encoded], steps.ToArray(), segments.Order().ToArray());
        var arbitrary = Arb.From(generator, replay => ChaosShrinker.Candidates(replay, [1]));
        var property = Prop.ForAll(arbitrary, replay =>
        {
            var item = cases.Single(candidate => candidate.Name == replay.Id.Format);
            CodecResult result;
            try { result = Execute(item, replay); }
            catch (InvalidDataException) { return true; } // The plan no longer applies to its input.

            if (result.Failure is not null)
                TestContext.Current.AddAttachment("Codec replay", replay.Serialise(), replaceExistingValue: true);
            return result.Failure is null;
        });
        Check.One(Config.QuickThrowOnFailure.WithMaxTest(ChaosConfig.FsCheckIterations), property);

        static Gen<ByteMutation> Step(int size) =>
            from kind in Gen.Elements(Enum.GetValues<MutationKind>())
            from offset in Gen.Choose(1, size - 1)
            from length in Gen.Choose(1, Math.Max(1, size - offset))
            from value in Gen.Choose(0, 255)
            select kind switch
            {
                MutationKind.FlipBit => new ByteMutation(kind, offset, 1, [(byte)(value % 8)]),
                MutationKind.Overwrite => new ByteMutation(kind, offset, length, Enumerable.Repeat((byte)value, length).ToArray()),
                MutationKind.Insert => new ByteMutation(kind, offset, 0, [(byte)value]),
                MutationKind.Append => new ByteMutation(kind, size, 0, [(byte)value]),
                MutationKind.Truncate => new ByteMutation(kind, offset, 0, []),
                _ => new ByteMutation(kind, offset, length, [])
            };
    }

    // Produced by ChaosShrinker.Minimise from the complex plan below and saved, so the replay
    // runs without FsCheck or the generator.
    private const string SavedMinimalTruncation =
        """{"Version":1,"Id":{"Format":"Int32LE","Region":"body","Scenario":"minimised"},"Steps":[{"Kind":"Truncate","Offset":1,"Length":0,"Payload":""}],"SegmentEnds":[],"Kind":"Codec","Input":{"Length":5,"Sha256":"585BFCC9652BBBCDEF5293BA40C0F3A1CBEDED1DD39A08E0359956A50391BF71"}}""";

    [Fact]
    public void ShrinkingPreservesTheObservedFailureAndYieldsASavedReplay()
    {
        var item = AtomicityCases().Single(candidate => candidate.Name == "Int32LE");
        byte[] input = [0x42, .. item.Encoded];
        var complex = Plan(item, input,
        [
            new(MutationKind.FlipBit, 2, 1, [5]),
            new(MutationKind.Insert, 1, 0, [7, 7, 7]),
            new(MutationKind.Overwrite, 2, 2, [9, 9]),
            new(MutationKind.Truncate, 3, 0, []),
        ], [1, 2]) with { Id = new("Int32LE", "body", "minimised") };
        var observed = Execute(item, complex).Outcome;
        Assert.Equal(CodecOutcomeKind.Format, observed.Kind);

        // Reproduces only with the same classification; a different failure is not a smaller case.
        var minimal = ChaosShrinker.Minimise(complex, candidate => Execute(item, candidate).Outcome == observed, [1]);
        Assert.Single(minimal.Steps);
        Assert.Empty(minimal.SegmentEnds);
        Assert.Equal(SavedMinimalTruncation, minimal.Serialise());

        var saved = ChaosReplayEnvelope.Parse(SavedMinimalTruncation);
        Assert.Equal(observed, Execute(item, saved).Outcome);
    }

    [Fact]
    public void ReplayCodecCase()
    {
        var replay = ChaosReplayFile.TryRead(ChaosReplayKind.Codec)
            ?? ChaosReplayEnvelope.Parse(SavedMinimalTruncation);
        var item = AtomicityCases().SingleOrDefault(candidate => candidate.Name == replay.Id.Format)
            ?? throw new InvalidDataException($"Unknown codec replay target '{replay.Id.Format}'.");
        var result = Execute(item, replay);
        Assert.True(result.Failure is null, $"{result.Failure} {replay.Serialise()}");
    }

    private static CodecResult Execute(AtomicityCase item, ChaosReplayEnvelope replay)
    {
        byte[] bytes = replay.Replay([0x42, .. item.Encoded], new());
        if (bytes.Length < 1)
            throw new InvalidDataException("The replay removed the reader prefix.");
        return item.Run(ChaosReplayEnvelope.Split(bytes, replay.SegmentEnds));
    }

    private static ChaosReplayEnvelope Plan(AtomicityCase item, byte[] input, ByteMutation mutation, int[] segments) =>
        Plan(item, input, [mutation], segments);

    private static ChaosReplayEnvelope Plan(AtomicityCase item, byte[] input, ByteMutation[] steps, int[] segments) =>
        new(1, new(item.Name, "body", string.Join("+", steps.Select(step => step.Kind))), steps, segments)
        {
            Kind = ChaosReplayKind.Codec,
            Input = ChaosInputIdentity.Of(input)
        };

    // Every offset of the value, every mutation kind and two values where a payload applies.
    private static IEnumerable<ByteMutation> Mutations(int size)
    {
        for (int offset = 1; offset < size; offset++)
        {
            yield return new(MutationKind.Truncate, offset, 0, []);
            yield return new(MutationKind.FlipBit, offset, 1, [0]);
            yield return new(MutationKind.FlipBit, offset, 1, [7]);
            yield return new(MutationKind.Overwrite, offset, 1, [0x00]);
            yield return new(MutationKind.Overwrite, offset, 1, [0xFF]);
            yield return new(MutationKind.Delete, offset, 1, []);
            yield return new(MutationKind.Insert, offset, 0, [0x80]);
            yield return new(MutationKind.Duplicate, offset, 1, []);
        }
        yield return new(MutationKind.Append, size, 0, [0xFF]);
    }

    private static IEnumerable<int[]> Segmentations(int size, ByteMutation mutation)
    {
        int length = mutation.Kind switch
        {
            MutationKind.Truncate => mutation.Offset,
            MutationKind.Delete => size - 1,
            MutationKind.Insert or MutationKind.Duplicate or MutationKind.Append => size + 1,
            _ => size
        };
        yield return [];
        if (length > 2)
            yield return [length / 2];
        if (length > 1)
            yield return Enumerable.Range(1, length - 1).ToArray();
    }

    private sealed record CodecResult(CodecOutcome Outcome, long Consumed, string? Failure);

    private sealed record AtomicityCase(string Member, string Name, byte[] Encoded, Func<ReadOnlySequence<byte>, CodecResult> Run);

    private static AtomicityCase Case<T>(string member, ICodec<T> codec, T value, string? name = null)
    {
        byte[] encoded = Codec.EncodeToArray(codec, value);
        return new(member, name ?? member, encoded, sequence => Decode(codec, sequence, name ?? member));
    }

    // Checks the reader independently of the exception: a structured failure must leave the
    // sequence, position and consumed count exactly as they were before the call.
    private static CodecResult Decode<T>(ICodec<T> codec, ReadOnlySequence<byte> sequence, string name)
    {
        var reader = new SequenceReader<byte>(sequence);
        reader.Advance(1);
        var start = reader.Position;
        byte[] unread = reader.UnreadSequence.ToArray();
        try
        {
            codec.Decode(ref reader, Context());
            return new(CodecOutcome.Decoded, reader.Consumed, null);
        }
        catch (Exception error)
        {
            var outcome = CodecOutcome.Classify(error);
            if (!outcome.IsStructured)
                return new(outcome, reader.Consumed, $"{name} threw {outcome}: {error.Message.ReplaceLineEndings(" ")}");
            bool atomic = reader.Consumed == 1 && reader.Sequence.Start.Equals(sequence.Start) &&
                reader.Sequence.End.Equals(sequence.End) && reader.Position.Equals(start) &&
                reader.UnreadSequence.ToArray().AsSpan().SequenceEqual(unread);
            return new(outcome, reader.Consumed, atomic ? null : $"{name} moved the reader on {outcome}: consumed {reader.Consumed}");
        }
    }

    private static CodecContext Context() => new(CodecOptions.Default, CodecRegistry.Default);

    private sealed record Shape(int Value);

    private static IEnumerable<AtomicityCase> AtomicityCases()
    {
        yield return Case(nameof(Codec.Bool), Codec.Bool, true);
        yield return Case(nameof(Codec.Int8), Codec.Int8, (sbyte)-5);
        yield return Case(nameof(Codec.UInt8), Codec.UInt8, (byte)200);
        yield return Case(nameof(Codec.Int16LE), Codec.Int16LE, (short)-300);
        yield return Case(nameof(Codec.Int16BE), Codec.Int16BE, (short)-300);
        yield return Case(nameof(Codec.UInt16LE), Codec.UInt16LE, (ushort)60000);
        yield return Case(nameof(Codec.UInt16BE), Codec.UInt16BE, (ushort)60000);
        yield return Case(nameof(Codec.Int32LE), Codec.Int32LE, 42);
        yield return Case(nameof(Codec.Int32BE), Codec.Int32BE, -42);
        yield return Case(nameof(Codec.UInt32LE), Codec.UInt32LE, uint.MaxValue);
        yield return Case(nameof(Codec.UInt32BE), Codec.UInt32BE, 7u);
        yield return Case(nameof(Codec.Int64LE), Codec.Int64LE, long.MaxValue);
        yield return Case(nameof(Codec.Int64BE), Codec.Int64BE, long.MinValue);
        yield return Case(nameof(Codec.UInt64LE), Codec.UInt64LE, ulong.MaxValue);
        yield return Case(nameof(Codec.UInt64BE), Codec.UInt64BE, 9UL);
        yield return Case(nameof(Codec.VarInt32), Codec.VarInt32, int.MinValue);
        yield return Case(nameof(Codec.VarUInt32), Codec.VarUInt32, uint.MaxValue);
        yield return Case(nameof(Codec.VarInt64), Codec.VarInt64, long.MaxValue);
        yield return Case(nameof(Codec.VarUInt64), Codec.VarUInt64, ulong.MaxValue);
        yield return Case(nameof(Codec.Float32LE), Codec.Float32LE, 0.25f);
        yield return Case(nameof(Codec.Float32BE), Codec.Float32BE, -0.5f);
        yield return Case(nameof(Codec.Float64LE), Codec.Float64LE, 0.125);
        yield return Case(nameof(Codec.Float64BE), Codec.Float64BE, -2.5);
        yield return Case(nameof(Codec.GuidDotNet), Codec.GuidDotNet, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        yield return Case(nameof(Codec.GuidRfc4122), Codec.GuidRfc4122, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        yield return Case(nameof(Codec.Utf8String), Codec.Utf8String(4), "test");
        yield return Case(nameof(Codec.Utf8StringRemaining), Codec.LengthPrefixed(Codec.VarUInt32, Codec.Utf8StringRemaining()), "tail", "Utf8StringRemaining");
        yield return Case(nameof(Codec.Utf8BytesOwned), Codec.Utf8BytesOwned(3), "abc"u8.ToArray());
        yield return Case(nameof(Codec.Utf8BytesBorrowed), Codec.Utf8BytesBorrowed(3), new ReadOnlySequence<byte>("abc"u8.ToArray()));
        yield return Case(nameof(Codec.BytesOwned), Codec.BytesOwned(3), new byte[] { 1, 2, 3 });
        yield return Case(nameof(Codec.BytesBorrowed), Codec.BytesBorrowed(3), new ReadOnlySequence<byte>([1, 2, 3]));
        yield return Case(nameof(Codec.BytesOwnedRemaining), Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesOwnedRemaining()), new byte[] { 4, 5 }, "BytesOwnedRemaining");
        yield return Case(nameof(Codec.BytesBorrowedRemaining), Codec.LengthPrefixed(Codec.VarUInt32, Codec.BytesBorrowedRemaining()), new ReadOnlySequence<byte>([4, 5]), "BytesBorrowedRemaining");
        // Structural primitives are exercised directly: a rewinding combinator would hide a moved reader.
        yield return Case(nameof(Codec.Skip), Codec.Skip(2), Unit.Value);
        yield return Case(nameof(Codec.Padding), Codec.Padding(3, 0xAA), Unit.Value);
        yield return Case(nameof(Codec.Magic), Codec.Magic(0x4C43u), Unit.Value);
        yield return Case(nameof(Codec.Magic), Codec.Magic(1, 2, 3), Unit.Value, "MagicBytes");
        yield return Case(nameof(Codec.Optional), Codec.Optional(Codec.Utf8String(4), Codec.Bool), "test");
        yield return Case(nameof(Codec.Optional), Codec.Optional(Codec.Utf8String(4), Codec.UInt8, (byte)0, (byte)1), "test", "OptionalSentinel");
        yield return Case(nameof(Codec.Repeat), Codec.Int32LE.Repeat(2), (IReadOnlyList<int>)[1, 2]);
        yield return Case(nameof(Codec.RepeatPrefixed), Codec.Int16LE.RepeatPrefixed(Codec.VarUInt32), (IReadOnlyList<short>)[1, 2]);
        yield return Case(nameof(Codec.Record), Codec.Record<Shape>().Field("value", v => v.Value, Codec.VarInt32).Build<int>(v => new Shape(v)), new Shape(300));
        yield return Case(nameof(Codec.Choice), Codec.Choice<byte, byte>(Codec.UInt8, Codec.Case<byte, byte>((byte)42, "answer", Codec.UInt8)), (byte)42);
        yield return Case(nameof(Codec.Versioned), Codec.Versioned<int, byte>(Codec.UInt8, Codec.VersionCase<int, int>((byte)2, "v2", Codec.Int32LE)), 7);
        yield return Case(nameof(Codec.VersionEnvelope), Codec.VersionEnvelope<byte[], byte>(Codec.UInt8,
            new LongFromVarUInt(), (_, bytes) => bytes, Codec.VersionCase<byte[], byte[]>((byte)1, "v1", Codec.BytesOwnedRemaining())), new byte[] { 1, 2 });
        yield return Case(nameof(Codec.LengthPrefixed), Codec.LengthPrefixed(Codec.VarUInt32, Codec.Utf8StringRemaining(), TrailingDataPolicy.Allow), "text");
        yield return Case(nameof(Codec.FixedFrame), Codec.FixedFrame(6, Codec.Int32LE, FramePadding.ZeroFill, TrailingDataPolicy.Allow), 42);
        yield return Case(nameof(Codec.WithChecksum), Codec.WithChecksum(Codec.Int32LE, ChecksumAlgorithms.Crc32, ChecksumPlacement.Header), 42);
        yield return Case(nameof(Codec.WithCompression), Codec.WithCompression(Codec.BytesOwned(3)), new byte[] { 1, 2, 3 });
        yield return Case(nameof(Codec.Map), Codec.Int32LE.Map(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture), int.Parse), "12");
        yield return Case(nameof(Codec.Then), Codec.UInt8.Then(Codec.Int16LE), (short)5);
        yield return Case(nameof(Codec.Validate), Codec.Int32LE.Validate(v => v > 0, "positive"), 5);
    }

    // VersionEnvelope requires an ICodec<long> body length.
    private sealed class LongFromVarUInt : ICodec<long>
    {
        public long Decode(ref SequenceReader<byte> reader, CodecContext context) => (long)Codec.VarUInt64.Decode(ref reader, context);
        public void Encode(long value, IBufferWriter<byte> writer, CodecContext context) => Codec.VarUInt64.Encode((ulong)value, writer, context);
    }

    #endregion

    #region Catalogued frames

    private static readonly byte[][] FrameBodies = [[], [42], [1, 2, 3, 4]];

    [Fact]
    public void ReplayCataloguedFrame()
    {
        if (ChaosReplayFile.TryRead(ChaosReplayKind.Frame) is { } saved)
        {
            ReplayFrame(saved.Serialise());
            return;
        }

        var file = CodecCatalog.Default.Files.First(item => item.CurrentFormatVersion.HasValue);
        string path = Path.Combine(fixture.Path, "frame-example.bin");
        CodecFileWriter.WriteAtomically(path, file.FormatId, file.CurrentFormatVersion!.Value, false, output => output.WriteBytes([42]));
        var example = FramePlan(file, File.ReadAllBytes(path), 1, "magic", new(MutationKind.FlipBit, 0, 1, [0]));
        ReplayFrame(example.Serialise());
        Assert.Throws<InvalidDataException>(() => ReplayFrame((example with { Id = example.Id with { Region = "unknown" } }).Serialise()));
        Assert.Throws<InvalidDataException>(() => ReplayFrame((example with { TargetVersion = example.TargetVersion + 1 }).Serialise()));
        Assert.Throws<InvalidDataException>(() => ReplayFrame((example with { Id = example.Id with { Format = "leancorpus.missing" } }).Serialise()));
        Assert.Throws<InvalidDataException>(() => ReplayFrame((example with { Input = new(example.Input!.Length, new string('0', 64)) }).Serialise()));
        Assert.Throws<InvalidDataException>(() => ReplayFrame((example with { Kind = ChaosReplayKind.Codec }).Serialise()));
    }

    private static ChaosReplayEnvelope FramePlan(CodecFileDescriptor file, byte[] frame, int bodyLength, string region, ByteMutation mutation)
        => new(1, new(file.FormatId, region, $"{bodyLength}-{mutation.Kind}"), [mutation], [])
        {
            Kind = ChaosReplayKind.Frame,
            TargetVersion = file.CurrentFormatVersion,
            Input = ChaosInputIdentity.Of(frame)
        };

    private void ReplayFrame(string json)
    {
        var replay = ChaosReplayEnvelope.Parse(json);
        if (replay.Kind != ChaosReplayKind.Frame)
            throw new InvalidDataException("Expected a frame replay.");
        var file = CodecCatalog.Default.Files.SingleOrDefault(item => item.FormatId == replay.Id.Format);
        if (file?.CurrentFormatVersion is not int version || replay.TargetVersion != version)
            throw new InvalidDataException("Unknown, externally framed or stale replay target.");

        // Reconstruct the fixture from the catalogue. The replay never supplies a write path.
        string path = Path.Combine(fixture.Path, $"frame-replay-{Guid.NewGuid():N}.bin");
        foreach (var body in FrameBodies)
        {
            CodecFileWriter.WriteAtomically(path, file.FormatId, version, false, output => output.WriteBytes(body));
            byte[] bytes = File.ReadAllBytes(path);
            foreach (var (region, mutation, _) in FrameMutations(bytes.Length, body.Length))
            {
                var candidate = FramePlan(file, bytes, body.Length, region, mutation);
                if (candidate.Serialise() != replay.Serialise())
                    continue;
                AssertFrameRejected(path, file, bytes, replay);
                File.Delete(path);
                return;
            }
        }
        File.Delete(path);
        throw new InvalidDataException("The frame version, fixture or mutation no longer matches the replay.");
    }

    private static CodecOutcome AssertFrameRejected(string path, CodecFileDescriptor file, byte[] bytes, ChaosReplayEnvelope plan)
    {
        File.WriteAllBytes(path, plan.Replay(bytes, new(MaximumBytes: 1024)));
        var error = Assert.ThrowsAny<Exception>(() =>
        {
            using var input = new IndexInput(path);
            using var session = CodecFileReader.Open(input, file);
            session.ValidateChecksum();
        });
        var outcome = CodecOutcome.Classify(error);
        Assert.True(outcome.Kind == CodecOutcomeKind.File, $"{outcome}: {error}");
        return outcome;
    }

    [Fact]
    public void EveryCataloguedFrameRejectsCorruptionWithItsErrorCode()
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
        var mismatches = new List<string>();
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

                foreach (var (region, mutation, expected) in FrameMutations(bytes.Length, body.Length))
                {
                    var plan = FramePlan(file, bytes, body.Length, region, mutation);
                    try
                    {
                        var outcome = AssertFrameRejected(path, file, bytes, plan);
                        if (!expected.Contains(Enum.Parse<CodecFileErrorCode>(outcome.Code)))
                            mismatches.Add($"{file.FormatId} {region} {mutation.Kind}: {outcome.Code} {plan.Serialise()}");
                    }
                    catch
                    {
                        TestContext.Current.AddAttachment("Frame replay", plan.Serialise(), replaceExistingValue: true);
                        throw;
                    }
                }
                File.Delete(path);
            }
        }
        Assert.Empty(remaining);
        Assert.Empty(mismatches);
    }

    // ADR026 frame regions. Each mutation names the error codes that may classify it.
    private static IEnumerable<(string Region, ByteMutation Mutation, CodecFileErrorCode[] Expected)> FrameMutations(int size, int bodyLength)
    {
        CodecFileErrorCode[] header = [CodecFileErrorCode.InvalidFormatIdentifier, CodecFileErrorCode.FormatMismatch,
            CodecFileErrorCode.TruncatedHeader, CodecFileErrorCode.InvalidBodyLength, CodecFileErrorCode.LimitExceeded,
            CodecFileErrorCode.UnknownFormat];
        (string Name, int Offset, CodecFileErrorCode[] Expected)[] regions =
        [
            ("magic", 0, [CodecFileErrorCode.InvalidMagic]),
            ("frame-version", 4, [CodecFileErrorCode.UnsupportedFrameVersion]),
            ("identifier-length", 5, header),
            ("format-version", 9, [CodecFileErrorCode.UnsupportedFormatVersion]),
            ("flags", 10, [CodecFileErrorCode.InvalidFlags]),
            ("checksum-algorithm", 14, [CodecFileErrorCode.UnsupportedChecksumAlgorithm, CodecFileErrorCode.ChecksumMismatch]),
            ("reserved", 15, [CodecFileErrorCode.InvalidFlags]),
            ("identifier", 16, [CodecFileErrorCode.FormatMismatch, CodecFileErrorCode.InvalidFormatIdentifier]),
            ("body-length", size - 16, [CodecFileErrorCode.InvalidBodyLength, CodecFileErrorCode.TruncatedBody, CodecFileErrorCode.ChecksumMismatch]),
            ("checksum", size - 1, [CodecFileErrorCode.ChecksumMismatch])
        ];
        foreach (var region in regions)
            yield return (region.Name, new(MutationKind.FlipBit, region.Offset, 1, [0]), region.Expected);

        CodecFileErrorCode[] trailer = [CodecFileErrorCode.InvalidMagic, CodecFileErrorCode.TruncatedBody,
            CodecFileErrorCode.InvalidBodyLength, CodecFileErrorCode.ChecksumMismatch];
        yield return ("trailer", new(MutationKind.Truncate, size - 1, 1, []), trailer);
        yield return ("trailer", new(MutationKind.Append, size, 0, [255]), trailer);
        yield return ("magic", new(MutationKind.Overwrite, 0, 4, [0, 0, 0, 0]), [CodecFileErrorCode.InvalidMagic]);
        if (bodyLength == 0)
            yield break;
        int start = size - 16 - bodyLength;
        CodecFileErrorCode[] body = [CodecFileErrorCode.ChecksumMismatch, CodecFileErrorCode.InvalidBodyLength,
            CodecFileErrorCode.TruncatedBody, CodecFileErrorCode.InvalidMagic];
        yield return ("body", new(MutationKind.FlipBit, start, 1, [0]), [CodecFileErrorCode.ChecksumMismatch]);
        yield return ("body", new(MutationKind.Insert, start, 0, [42]), body);
        yield return ("body", new(MutationKind.Delete, start, 1, []), body);
        yield return ("body", new(MutationKind.Duplicate, start, 1, []), body);
    }

    #endregion
}

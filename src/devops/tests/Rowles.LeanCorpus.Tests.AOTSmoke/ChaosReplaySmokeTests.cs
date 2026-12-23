using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;
using Xunit;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public sealed class ChaosReplaySmokeTests
{
    [Fact]
    public void ReplayRestoresThreeEncodedValues()
    {
        Check(Codec.VarInt32, 1234);
        Check(Codec.Int64LE, long.MaxValue);
        Check(Codec.Utf8String(4), "text");
    }

    [Fact]
    public void FullEnvelopeRoundTripsThroughGeneratedJson()
    {
        byte[] input = [1, 2, 3, 4];
        var plan = new ChaosReplayEnvelope(1, new("smoke", "body", "full"), [new(MutationKind.Truncate, 2, 0, [])], [1])
        {
            Kind = ChaosReplayKind.Storage,
            TargetVersion = 3,
            Input = ChaosInputIdentity.Of(input),
            Io = new ChaosIoPlan(8, [new ChaosIoRule("Write", "PartialWrite", ".pos", 2, 1, "DataFilesPersisted", "seg_0.pos", 0, 4)]),
            Commands = ["Add(1)", "Commit()"]
        };
        string json = plan.Serialise();
        var parsed = ChaosReplayEnvelope.Parse(json);
        // Enums are written as names by the source-generated context, so trimming must keep them.
        Assert.Contains("\"Kind\":\"Storage\"", json);
        Assert.Equal(json, parsed.Serialise());
        Assert.Equal(3, parsed.TargetVersion);
        Assert.Equal(["Add(1)", "Commit()"], parsed.Commands);
        Assert.Equal(new byte[] { 1, 2 }, parsed.Replay(input, new()));
        Assert.Throws<InvalidDataException>(() => parsed.Replay([9, 9, 9, 9], new()));
        Assert.Throws<InvalidDataException>(() => ChaosReplayEnvelope.Parse(json.Replace("seg_0.pos", "../seg_0.pos")));
    }

    private static void Check<T>(ICodec<T> codec, T value)
    {
        var mutation = new ByteMutation(MutationKind.FlipBit, 0, 1, [2]);
        var plan = new ChaosReplayEnvelope(1, new("smoke", "prefix", "bit"), [mutation], []);
        var replay = ChaosReplayEnvelope.Parse(plan.Serialise());
        var encoded = Codec.EncodeToArray(codec, value);
        var damaged = replay.Replay(encoded, new());
        Assert.NotEqual(encoded[0], damaged[0]);
        Assert.Equal(value, Codec.Decode(codec, replay.Replay(damaged, new())));
    }
}

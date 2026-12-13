using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Tests.Shared.Chaos;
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

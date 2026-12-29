using System.Buffers;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit.Codecs;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class DependentFieldFactoryTests
{
    [Fact(DisplayName = "DependentFieldFactory: Constructor sets FieldName correctly")]
    public void Constructor_SetsFieldName()
    {
        var factory = Codec.From<string, int>("length", _ => Codec.VarInt32);
        Assert.Equal("length", factory.FieldName);
    }

    [Fact(DisplayName = "DependentFieldFactory: Constructor sets Factory correctly")]
    public void Constructor_SetsFactory()
    {
        var factory = Codec.From<string, int>("len", dep => dep == "wide" ? Codec.Int32LE : Codec.VarInt32);

        Assert.Same(Codec.Int32LE, factory.Factory("wide"));
        Assert.Same(Codec.VarInt32, factory.Factory("narrow"));
    }

    [Fact(DisplayName = "DependentFieldFactory: Constructor throws ArgumentNullException when fieldName is null")]
    public void Constructor_NullFieldName_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            Codec.From<string, int>(null!, _ => Codec.VarInt32));
    }

    [Fact(DisplayName = "DependentFieldFactory: Constructor throws ArgumentNullException when factory is null")]
    public void Constructor_NullFactory_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            Codec.From<string, int>("name", null!));
    }

    [Fact(DisplayName = "DependentFieldFactory: Factory can be invoked with a TDep value and returns an ICodec<TOut>")]
    public void Factory_Invocation_ReturnsCodec()
    {
        var factory = Codec.From<int, int>("source", dep => Codec.VarInt32);

        ICodec<int> codec = factory.Factory(42);

        Assert.NotNull(codec);
        Assert.Same(Codec.VarInt32, codec);
    }

    [Fact(DisplayName = "DependentFieldFactory: Factory produces different codec based on TDep")]
    public void Factory_ProducesDifferentCodecBasedOnDep()
    {
        var factory = Codec.From<int, int>("source", dep =>
            dep > 100 ? Codec.Int32LE : Codec.VarInt32);

        ICodec<int> large = factory.Factory(200);
        ICodec<int> small = factory.Factory(50);

        Assert.Same(Codec.Int32LE, large);
        Assert.Same(Codec.VarInt32, small);
    }

    [Fact(DisplayName = "DependentFieldFactory: Works with string TDep and different TOut")]
    public void Factory_StringDep_DifferentOut()
    {
        var factory = Codec.From<string, byte[]>("payload", dep =>
            Codec.FixedFrame(dep.Length, Codec.BytesOwnedRemaining(), FramePadding.Exact, TrailingDataPolicy.Allow));

        ICodec<byte[]> codec = factory.Factory("hello");

        Assert.Equal([1, 2, 3, 4, 5], Codec.EncodeToArray(codec, [1, 2, 3, 4, 5]));
        Assert.Equal([1, 2, 3, 4, 5], Codec.Decode(codec, [1, 2, 3, 4, 5]));
        Assert.ThrowsAny<Exception>(() => Codec.EncodeToArray(codec, [1, 2, 3, 4]));
    }

    [Fact(DisplayName = "DependentFieldFactory: Can be used in RecordBuilder Field chain")]
    public void Factory_WorksInRecordBuilder()
    {
        var codec = Codec.Record<(int Len, byte[] Data)>()
            .Field("length", r => r.Len, Codec.VarInt32)
            .Field("data", r => r.Data,
                Codec.From<int, byte[]>("length", dep =>
                    Codec.FixedFrame(dep, Codec.BytesOwnedRemaining(), FramePadding.Exact, TrailingDataPolicy.Allow)))
            .Build((int len, byte[] data) => (len, data));

        foreach (byte[] data in new byte[][] { [0xAA, 0xBB, 0xCC], [0xDD], [1, 2, 3, 4, 5] })
        {
            // The trailing byte belongs to no field, so a frame of any other length reads the wrong data.
            byte[] encoded = Codec.EncodeToArray(codec, (data.Length, data));
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>([.. encoded, 0xEE]));
            var decoded = codec.Decode(ref reader, new CodecContext(CodecOptions.Default, CodecRegistry.Default));

            Assert.Equal(data.Length, decoded.Len);
            Assert.Equal(data, decoded.Data);
            Assert.Equal(1, reader.Remaining);
        }
    }
}

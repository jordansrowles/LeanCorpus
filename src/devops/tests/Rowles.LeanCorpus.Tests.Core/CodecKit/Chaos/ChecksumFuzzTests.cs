using Rowles.LeanCorpus.Codecs.CodecKit.Checksum.Providers;
using System.Buffers;
using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class ChecksumFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public ChecksumFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 50)]
    public void AnyPayload_EncodeWithChecksum_DecodeSucceeds(byte[] payload)
    {
        // Test with Crc32 + Header
        var codec = Codec.WithChecksum(
            Codec.BytesOwned(payload.Length),
            ChecksumAlgorithms.Crc32,
            ChecksumPlacement.Header);

        byte[] encoded = Codec.EncodeToArray(codec, payload);
        byte[] decoded = Codec.Decode(codec, encoded);

        Assert.Equal(payload, decoded);
        byte[] checksum = new Crc32Provider().Compute(new ReadOnlySequence<byte>(payload));
        Assert.Equal([.. checksum, .. payload], encoded);
    }

    [Property(MaxTest = 50)]
    public void AnyPayload_EncodeWithChecksum_CorruptOneByte_Fails(byte[] payload)
    {
        var codec = Codec.WithChecksum(
            Codec.BytesOwned(payload.Length),
            ChecksumAlgorithms.Crc32,
            ChecksumPlacement.Header);

        byte[] encoded = Codec.EncodeToArray(codec, payload);
        Assert.Equal(payload.Length + 4, encoded.Length);
        Assert.Equal(payload, Codec.Decode(codec, encoded));

        // With no body, the checksum itself is the only byte to damage.
        encoded[payload.Length == 0 ? 0 : 4] ^= 0xFF;
        Assert.Throws<ChecksumMismatchException>(() => Codec.Decode(codec, encoded));
    }

    [Property]
    public void DifferentPayloads_DifferentChecksums(byte[] payload1, ushort position, byte change)
    {
        if (payload1.Length == 0)
            return;

        // CRC32 always detects a change confined to 32 adjacent bits, so one changed byte can never collide.
        byte[] payload2 = (byte[])payload1.Clone();
        payload2[position % payload2.Length] ^= change == 0 ? (byte)1 : change;

        var codec = Codec.WithChecksum(
            Codec.BytesOwned(payload1.Length),
            ChecksumAlgorithms.Crc32,
            ChecksumPlacement.Header);

        byte[] encoded1 = Codec.EncodeToArray(codec, payload1);
        byte[] encoded2 = Codec.EncodeToArray(codec, payload2);

        // Extract checksum bytes from the header (first 4 bytes)
        byte[] checksum1 = encoded1[..4];
        byte[] checksum2 = encoded2[..4];

        Assert.NotEqual(checksum1, checksum2);
    }
}

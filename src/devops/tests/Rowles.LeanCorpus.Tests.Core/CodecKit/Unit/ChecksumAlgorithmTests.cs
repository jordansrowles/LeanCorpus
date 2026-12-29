using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum.Providers;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class ChecksumAlgorithmTests
{
    [Fact(DisplayName = "Crc32Provider matches a value worked out elsewhere")]
    public void Crc32_RoundTrip()
        => AssertChecksum(new Crc32Provider(), [0x01, 0x02, 0x03, 0x04], [0xCD, 0xFB, 0x3C, 0xB6]);

    [Fact(DisplayName = "Crc32Provider empty input produces correct hash")]
    public void Crc32_EmptyInput() => AssertChecksum(new Crc32Provider(), [], [0, 0, 0, 0]);

    [Fact(DisplayName = "Crc32Provider wrong checksum fails verification")]
    public void Crc32_WrongChecksum_FailsVerification()
    {
        var provider = new Crc32Provider();
        var data = new ReadOnlySequence<byte>([0x01, 0x02, 0x03, 0x04]);
        byte[] checksum = provider.Compute(data);
        Assert.True(provider.Verify(data, checksum));

        for (int bit = 0; bit < 32; bit++)
        {
            byte[] wrong = [.. checksum];
            wrong[bit / 8] ^= (byte)(1 << bit % 8);
            Assert.False(provider.Verify(data, wrong));
        }
    }

    [Fact(DisplayName = "Crc32Provider wrong checksum length fails verification")]
    public void Crc32_WrongChecksumLength_FailsVerification()
    {
        var provider = new Crc32Provider();
        var data = new ReadOnlySequence<byte>([0x01]);
        byte[] checksum = provider.Compute(data);

        for (int length = 0; length < 4; length++)
            Assert.False(provider.Verify(data, checksum[..length]));
        Assert.False(provider.Verify(data, [.. checksum, 0]));
    }

    [Fact(DisplayName = "Crc32Provider consistent hash for same data")]
    public void Crc32_ConsistentHash()
    {
        var provider = new Crc32Provider();
        byte[] data = new byte[1024];
        Random.Shared.NextBytes(data);

        byte[] checksum1 = provider.Compute(new ReadOnlySequence<byte>(data));
        byte[] checksum2 = provider.Compute(new ReadOnlySequence<byte>(data));

        Assert.Equal(checksum1, checksum2);
    }

    [Fact(DisplayName = "Crc32Provider different data produces different checksums")]
    public void Crc32_DifferentData_DifferentChecksum()
    {
        var provider = new Crc32Provider();
        byte[] data1 = [0x01, 0x02, 0x03];
        byte[] data2 = [0x01, 0x02, 0x04];

        byte[] checksum1 = provider.Compute(new ReadOnlySequence<byte>(data1));
        byte[] checksum2 = provider.Compute(new ReadOnlySequence<byte>(data2));

        Assert.NotEqual(checksum1, checksum2);
    }

    [Fact(DisplayName = "XxHash32Provider matches a value worked out elsewhere")]
    public void XxHash32_RoundTrip()
        => AssertChecksum(new XxHash32Provider(), [0x01, 0x02, 0x03, 0x04], [0x9C, 0xD1, 0x96, 0xFE]);

    [Fact(DisplayName = "XxHash32Provider empty input")]
    public void XxHash32_EmptyInput() => AssertChecksum(new XxHash32Provider(), [], [0x05, 0x5D, 0xCC, 0x02]);

    [Fact(DisplayName = "XxHash64Provider matches a value worked out elsewhere")]
    public void XxHash64_RoundTrip()
        => AssertChecksum(new XxHash64Provider(), [1, 2, 3, 4, 5, 6, 7, 8], [0x14, 0x6E, 0x64, 0x29, 0xEB, 0x43, 0x4C, 0x81]);

    [Fact(DisplayName = "XxHash64Provider empty input")]
    public void XxHash64_EmptyInput()
        => AssertChecksum(new XxHash64Provider(), [], [0x99, 0xE9, 0xD8, 0x51, 0x37, 0xDB, 0x46, 0xEF]);

    private static void AssertChecksum(IChecksumProvider provider, byte[] data, byte[] expected)
    {
        Assert.Equal(expected, provider.Compute(new ReadOnlySequence<byte>(data)));
        Assert.True(provider.Verify(new ReadOnlySequence<byte>(data), expected));
        expected[^1] ^= 0x01;
        Assert.False(provider.Verify(new ReadOnlySequence<byte>(data), expected));
    }

    [Fact(DisplayName = "All providers have consistent hashes for 1MB input")]
    public void AllProviders_1MB_Input_ConsistentHash()
    {
        byte[] data = new byte[1024 * 1024];
        Random.Shared.NextBytes(data);
        var seq = new ReadOnlySequence<byte>(data);

        var providers = new IChecksumProvider[]
        {
            new Crc32Provider(),
            new XxHash32Provider(),
            new XxHash64Provider(),
        };

        foreach (var provider in providers)
        {
            byte[] c1 = provider.Compute(seq);
            byte[] c2 = provider.Compute(seq);
            Assert.Equal(c1, c2);
        }
    }
}

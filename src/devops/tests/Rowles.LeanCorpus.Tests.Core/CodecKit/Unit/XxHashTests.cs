using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum;
using Rowles.LeanCorpus.Codecs.CodecKit.Checksum.Providers;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public class XxHashTests
{
    // ─── Test vectors from the xxHash specification ─────────────
    // Source: https://github.com/Cyan4973/xxHash/blob/dev/doc/xxhash_spec.md

    public static TheoryData<string, uint> XxHash32Vectors => new()
    {
        { "", 0x02CC5D05u },
        { "a", 0x550D7456u },
        { "abc", 0x32D153FFu },
        { "message digest", 0x7C948494u },
        { "abcdefghijklmnopqrstuvwxyz", 0x63A14D5Fu },
        { "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 0x9C285E64u },
        { "12345678901234567890123456789012345678901234567890123456789012345678901234567890", 0x9C05F475u },
    };

    public static TheoryData<string, ulong> XxHash64Vectors => new()
    {
        { "", 0xEF46DB3751D8E999ul },
        { "a", 0xD24EC4F1A98C6E5Bul },
        { "abc", 0x44BC2CF5AD770999ul },
        { "message digest", 0x066ED728FCEEB3BEul },
        { "abcdefghijklmnopqrstuvwxyz", 0xCFE1F278FA89835Cul },
        { "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 0xAAA46907D3047814ul },
        { "12345678901234567890123456789012345678901234567890123456789012345678901234567890", 0xE04A477F19EE145Dul },
    };

    // ─── XXH32 direct ───────────────────────────────────────────

    [Theory(DisplayName = "XxHash32.Compute matches spec test vectors")]
    [MemberData(nameof(XxHash32Vectors))]
    public void XxHash32_MatchesSpecVectors(string input, uint expected)
    {
        byte[] data = Encoding.ASCII.GetBytes(input);
        uint actual = XxHash32.Compute(data);
        Assert.Equal(expected, actual);
    }

    [Theory(DisplayName = "XxHash32.ToBytes returns spec vector as LE bytes")]
    [MemberData(nameof(XxHash32Vectors))]
    public void XxHash32_ToBytes_MatchesSpec(string input, uint expected)
    {
        byte[] data = Encoding.ASCII.GetBytes(input);
        byte[] bytes = XxHash32.ToBytes(data);
        Assert.Equal(4, bytes.Length);
        uint roundtripped = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        Assert.Equal(expected, roundtripped);
    }

    [Fact(DisplayName = "XxHash32 empty input")]
    public void XxHash32_Empty() => Assert.Equal(0x02CC5D05u, XxHash32.Compute([]));

    [Fact(DisplayName = "XxHash32 single byte")]
    public void XxHash32_SingleByte() => Assert.Equal(0x550D7456u, XxHash32.Compute([(byte)'a']));

    [Fact(DisplayName = "XxHash32 stripe boundary (15 bytes)")]
    public void XxHash32_StripeMinusOne() => Assert.Equal(0xDA7B17E8u, XxHash32.Compute("123456789012345"u8));

    [Fact(DisplayName = "XxHash32 stripe boundary (16 bytes)")]
    public void XxHash32_StripeExact() => Assert.Equal(0x03BF5152u, XxHash32.Compute("1234567890123456"u8));

    // ─── XXH64 direct ───────────────────────────────────────────

    [Theory(DisplayName = "XxHash64.Compute matches spec test vectors")]
    [MemberData(nameof(XxHash64Vectors))]
    public void XxHash64_MatchesSpecVectors(string input, ulong expected)
    {
        byte[] data = Encoding.ASCII.GetBytes(input);
        ulong actual = XxHash64.Compute(data);
        Assert.Equal(expected, actual);
    }

    [Theory(DisplayName = "XxHash64.ToBytes returns spec vector as LE bytes")]
    [MemberData(nameof(XxHash64Vectors))]
    public void XxHash64_ToBytes_MatchesSpec(string input, ulong expected)
    {
        byte[] data = Encoding.ASCII.GetBytes(input);
        byte[] bytes = XxHash64.ToBytes(data);
        Assert.Equal(8, bytes.Length);
        ulong roundtripped = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        Assert.Equal(expected, roundtripped);
    }

    [Fact(DisplayName = "XxHash64 empty input")]
    public void XxHash64_Empty() => Assert.Equal(0xEF46DB3751D8E999ul, XxHash64.Compute([]));

    // ─── Cross-consistency: XXH32 output matches own bytes ──────

    [Theory(DisplayName = "XxHash32 round-trip: hash → LE bytes → hash")]
    [MemberData(nameof(XxHash32Vectors))]
    public void XxHash32_RoundTrip(string input, uint expected)
    {
        byte[] data = Encoding.ASCII.GetBytes(input);
        uint h = XxHash32.Compute(data);
        byte[] bytes = XxHash32.ToBytes(data);
        Assert.Equal(expected, h);
        Assert.Equal(expected, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
    }

    /// <summary>The expected values come from zlib and from a separate implementation of the specification.</summary>
    [Theory(DisplayName = "Checksums: All at once and in pieces of any size give the right value")]
    [InlineData(0, 0x00000000u, 0x02CC5D05u, 0xEF46DB3751D8E999ul)]
    [InlineData(1, 0xA2681B02u, 0x15797FE8u, 0x50FF15A81340970Ful)]
    [InlineData(7, 0xCCFB95EBu, 0xC6FA6914u, 0xF782C3848E532481ul)]
    [InlineData(15, 0x8413B7C2u, 0x5CCF1876u, 0xCA39C52CB8832594ul)]
    [InlineData(16, 0x82838D06u, 0x4E171A5Cu, 0x2ACD3622CAA011B5ul)]
    [InlineData(17, 0x6D500D16u, 0x64067C5Bu, 0xDE8E2874CEBCBA99ul)]
    [InlineData(31, 0x00125702u, 0x0DA9A5C6u, 0x87C2CBBB147A5AD0ul)]
    [InlineData(32, 0x72081FA2u, 0xCD61F371u, 0x35FD97A9E4141FA0ul)]
    [InlineData(33, 0xD770B081u, 0xAF1EFBA0u, 0xF75077D1257CA1B2ul)]
    [InlineData(63, 0xEA807FEAu, 0x6A522B92u, 0x7D790AD7D27BD8C0ul)]
    [InlineData(64, 0x0AE54428u, 0x67D1337Fu, 0x2CE01112832B1039ul)]
    [InlineData(65, 0x0CB3940Cu, 0x4B477E04u, 0x5C3327658D1BB405ul)]
    [InlineData(10_000, 0x8A7E9957u, 0x4FD0A558u, 0xD8BFCDDF13F8E28Bul)]
    public void Checksums_AtOnceAndInPieces(int length, uint crc32, uint xxHash32, ulong xxHash64)
    {
        byte[] data = [.. Enumerable.Range(0, length).Select(static i => (byte)(i * 131 + (i >> 8) * 7 + 5))];
        Assert.Equal(xxHash32, XxHash32.Compute(data));
        Assert.Equal(xxHash64, XxHash64.Compute(data));

        foreach (int piece in (int[])[1, 3, 8, 15, 16, 17, 31, 32, 33, 100, 4_096, 65_536])
        {
            var crc = new Crc32Accumulator();
            var small = new XxHash32Accumulator();
            var large = new XxHash64Accumulator();
            for (int start = 0; start < length; start += piece)
            {
                var next = data.AsSpan(start, Math.Min(piece, length - start));
                crc.Append(next);
                small.Append(next);
                large.Append(next);
            }

            Assert.Equal(crc32, crc.GetChecksum());
            Assert.Equal(xxHash32, small.GetChecksum());
            Assert.Equal(xxHash64, large.GetChecksum());
        }
    }

    // ─── Provider integration ──────────────────────────────────

    [Fact(DisplayName = "XxHash32 provider registered and returns 4-byte checksums")]
    public void XxHash32_Provider_Registered()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32);
        Assert.NotNull(provider);
        Assert.Equal(4, provider.ChecksumByteLength);
        Assert.Equal(4, provider.Compute(new ReadOnlySequence<byte>([1, 2, 3])).Length);
        Assert.Equal(4, provider.Compute(ReadOnlySequence<byte>.Empty).Length);
    }

    [Fact(DisplayName = "XxHash64 provider registered and returns 8-byte checksums")]
    public void XxHash64_Provider_Registered()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash64);
        Assert.NotNull(provider);
        Assert.Equal(8, provider.ChecksumByteLength);
        Assert.Equal(8, provider.Compute(new ReadOnlySequence<byte>([1, 2, 3])).Length);
        Assert.Equal(8, provider.Compute(ReadOnlySequence<byte>.Empty).Length);
    }

    [Fact(DisplayName = "XxHash32 provider writes the known value of abc, lowest byte first")]
    public void XxHash32_Provider_MatchesKnownValue()
        => Assert.Equal([0xFF, 0x53, 0xD1, 0x32],
            CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32).Compute(new ReadOnlySequence<byte>("abc"u8.ToArray())));

    [Fact(DisplayName = "XxHash64 provider writes the known value of abc, lowest byte first")]
    public void XxHash64_Provider_MatchesKnownValue()
        => Assert.Equal([0x99, 0x09, 0x77, 0xAD, 0xF5, 0x2C, 0xBC, 0x44],
            CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash64).Compute(new ReadOnlySequence<byte>("abc"u8.ToArray())));

    // ─── Multi-segment (provider path) ──────────────────────────

    [Fact(DisplayName = "XxHash32 provider: single vs multi-segment produce identical output")]
    public void XxHash32_Provider_SingleVsMultiSegment()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32);
        byte[] data = new byte[500];
        new Random(42).NextBytes(data);

        byte[] single = provider.Compute(new ReadOnlySequence<byte>(data));
        byte[] multi = provider.Compute(MultiSegment(data, 7));
        byte[] multiLargeChunks = provider.Compute(MultiSegment(data, 128));

        Assert.Equal(single, multi);
        Assert.Equal(single, multiLargeChunks);
    }

    [Fact(DisplayName = "XxHash64 provider: single vs multi-segment produce identical output")]
    public void XxHash64_Provider_SingleVsMultiSegment()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash64);
        foreach (int length in new[] { 500, 4096, 4097, 20_000 })
        {
            byte[] data = [.. Enumerable.Range(0, length).Select(static i => (byte)(i * 31 >> 3))];
            byte[] single = provider.Compute(new ReadOnlySequence<byte>(data));
            byte[] multi = provider.Compute(MultiSegment(data, 7));
            byte[] multiLargeChunks = provider.Compute(MultiSegment(data, 128));

            Assert.Equal(single, multi);
            Assert.Equal(single, multiLargeChunks);
        }
    }

    // ─── Verify ─────────────────────────────────────────────────

    [Fact(DisplayName = "XxHash32 provider.Verify returns true for correct checksum")]
    public void XxHash32_Provider_Verify_True()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32);
        byte[] data = Encoding.ASCII.GetBytes("message digest");
        byte[] checksum = [0x94, 0x84, 0x94, 0x7C];
        Assert.Equal(checksum, provider.Compute(new ReadOnlySequence<byte>(data)));
        Assert.True(provider.Verify(new ReadOnlySequence<byte>(data), checksum));
    }

    [Fact(DisplayName = "XxHash32 provider.Verify returns false for wrong checksum")]
    public void XxHash32_Provider_Verify_False()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32);
        byte[] data = Encoding.ASCII.GetBytes("test");
        Assert.False(provider.Verify(new ReadOnlySequence<byte>(data), new byte[4]));
    }

    [Fact(DisplayName = "XxHash32 provider.Verify returns false for wrong-length checksum")]
    public void XxHash32_Provider_Verify_WrongLength()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32);
        var data = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes("x"));
        byte[] checksum = provider.Compute(data);
        Assert.True(provider.Verify(data, checksum));
        Assert.False(provider.Verify(data, checksum[..2]));
        Assert.False(provider.Verify(data, [.. checksum, 0]));
        Assert.False(provider.Verify(data, []));
    }

    [Fact(DisplayName = "XxHash64 provider.Verify returns true for correct checksum")]
    public void XxHash64_Provider_Verify_True()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash64);
        byte[] data = Encoding.ASCII.GetBytes("message digest");
        byte[] checksum = [0xBE, 0xB3, 0xEE, 0xFC, 0x28, 0xD7, 0x6E, 0x06];
        Assert.Equal(checksum, provider.Compute(new ReadOnlySequence<byte>(data)));
        Assert.True(provider.Verify(new ReadOnlySequence<byte>(data), checksum));
    }

    [Fact(DisplayName = "XxHash64 provider.Verify returns false for wrong checksum")]
    public void XxHash64_Provider_Verify_False()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash64);
        byte[] data = Encoding.ASCII.GetBytes("test");
        Assert.False(provider.Verify(new ReadOnlySequence<byte>(data), new byte[8]));
    }

    // ─── Determinism ────────────────────────────────────────────

    [Fact(DisplayName = "XxHash32 is deterministic across repeated calls")]
    public void XxHash32_Deterministic()
    {
        byte[] d = Encoding.ASCII.GetBytes("determinism-check-payload-v1");
        uint h1 = XxHash32.Compute(d);
        uint h2 = XxHash32.Compute(d);
        Assert.Equal(h1, h2);
    }

    [Fact(DisplayName = "XxHash64 is deterministic across repeated calls")]
    public void XxHash64_Deterministic()
    {
        byte[] d = Encoding.ASCII.GetBytes("determinism-check-payload-v1");
        ulong h1 = XxHash64.Compute(d);
        ulong h2 = XxHash64.Compute(d);
        Assert.Equal(h1, h2);
    }

    // ─── All-zero and all-0xFF payloads ─────────────────────────

    [Fact(DisplayName = "XxHash32 all-zero payload matches the reference value")]
    public void XxHash32_AllZero()
    {
        Assert.Equal(0xCEA24005u, XxHash32.Compute(new byte[256]));
    }

    [Fact(DisplayName = "XxHash64 all-zero payload matches the reference value")]
    public void XxHash64_AllZero()
    {
        Assert.Equal(0x34C0D99CF5A71A60ul, XxHash64.Compute(new byte[256]));
    }

    [Fact(DisplayName = "XxHash32 all-0xFF payload matches the reference value")]
    public void XxHash32_AllFF()
    {
        byte[] d = new byte[256];
        Array.Fill(d, (byte)0xFF);
        Assert.Equal(0x27767314u, XxHash32.Compute(d));
    }

    [Fact(DisplayName = "XxHash64 all-0xFF payload matches the reference value")]
    public void XxHash64_AllFF()
    {
        byte[] d = new byte[256];
        Array.Fill(d, (byte)0xFF);
        Assert.Equal(0x07E978883FE453A5ul, XxHash64.Compute(d));
    }

    // ─── Thread safety for providers ────────────────────────────

    [Fact(DisplayName = "XxHash32 provider is thread-safe")]
    public void XxHash32_Provider_ThreadSafe()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash32);
        // Data in one piece and in several, short and long, with a different answer for each.
        var inputs = Enumerable.Range(0, 16).Select(i =>
        {
            byte[] data = [.. Enumerable.Range(0, 100 + i * 600).Select(j => (byte)(j * (i + 3)))];
            return i % 2 == 0 ? new ReadOnlySequence<byte>(data) : MultiSegment(data, 97);
        }).ToArray();
        byte[][] expected = [.. inputs.Select(input => provider.Compute(input))];
        Assert.Equal(inputs.Length, expected.Select(Convert.ToHexString).Distinct().Count());

        System.Threading.Tasks.Parallel.For(0, 2000, i =>
            Assert.Equal(expected[i % inputs.Length], provider.Compute(inputs[i % inputs.Length])));
    }

    [Fact(DisplayName = "XxHash64 provider is thread-safe")]
    public void XxHash64_Provider_ThreadSafe()
    {
        var provider = CodecRegistry.Default.GetChecksumProvider(ChecksumAlgorithms.XxHash64);
        // Data in one piece and in several, short and long, with a different answer for each.
        var inputs = Enumerable.Range(0, 16).Select(i =>
        {
            byte[] data = [.. Enumerable.Range(0, 100 + i * 600).Select(j => (byte)(j * (i + 3)))];
            return i % 2 == 0 ? new ReadOnlySequence<byte>(data) : MultiSegment(data, 97);
        }).ToArray();
        byte[][] expected = [.. inputs.Select(input => provider.Compute(input))];
        Assert.Equal(inputs.Length, expected.Select(Convert.ToHexString).Distinct().Count());

        System.Threading.Tasks.Parallel.For(0, 2000, i =>
            Assert.Equal(expected[i % inputs.Length], provider.Compute(inputs[i % inputs.Length])));
    }

    // ─── Helpers ─────────────────────────────────────────────────

    private static ReadOnlySequence<byte> MultiSegment(byte[] data, int chunkSize)
    {
        if (data.Length == 0) return new ReadOnlySequence<byte>([]);
        var first = new MemorySegment(data.AsMemory(0, Math.Min(chunkSize, data.Length)));
        MemorySegment last = first;
        int offset = chunkSize;
        while (offset < data.Length)
        {
            int len = Math.Min(chunkSize, data.Length - offset);
            last = last.Append(data.AsMemory(offset, len));
            offset += len;
        }
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class MemorySegment : ReadOnlySequenceSegment<byte>
    {
        public MemorySegment(ReadOnlyMemory<byte> memory) => Memory = memory;
        public MemorySegment Append(ReadOnlyMemory<byte> memory)
        {
            var seg = new MemorySegment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = seg;
            return seg;
        }
    }
}

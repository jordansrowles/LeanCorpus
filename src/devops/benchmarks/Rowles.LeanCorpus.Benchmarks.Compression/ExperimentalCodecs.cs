using System.Buffers;
using System.IO.Compression;
using K4os.Compression.LZ4;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Compression.LZ4;
using Rowles.LeanCorpus.Compression.Snappy;
using Rowles.LeanCorpus.Compression.Zstandard;
using ZstdSharp;

namespace Rowles.LeanCorpus.Benchmarks.Compression;

/// <summary>
/// Benchmark-only codec variants registered under non-shipping policy bytes (200 and above).
/// They answer which level would move a codec onto the size, write and read Pareto front without
/// adding level configuration to the engine. Segments written with them are benchmark fixtures only.
/// </summary>
internal static class ExperimentalCodecs
{
    internal const byte DeflateOptimal = 200;
    internal const byte DeflateSmallest = 201;
    internal const byte BrotliQuality4 = 202;
    internal const byte BrotliQuality6 = 203;
    internal const byte ZstdSharpLevel1 = 204;
    internal const byte ZstdSharpLevel9 = 205;
    internal const byte Lz4HighCompression = 206;
    internal const byte BclZstandardLevel1 = 210;
    internal const byte BclZstandardLevel3 = 211;
    internal const byte BclZstandardLevel9 = 212;

    /// <summary>Captures raw stored-field blocks and stores them uncompressed.</summary>
    internal const byte Recording = 250;

    private static readonly object SyncRoot = new();
    private static bool _registered;

    /// <summary>Every codec a benchmark may select, by display name.</summary>
    internal static IReadOnlyList<(string Name, byte PolicyByte)> All { get; } = BuildAll();

    /// <summary>Registers the shipping optional packages and every experimental codec once per process.</summary>
    internal static void RegisterAll()
    {
        lock (SyncRoot)
        {
            if (_registered)
                return;
            TryRegister(Lz4Compression.Register);
            TryRegister(SnappyCompression.Register);
            TryRegister(ZstandardCompression.Register);
            Register(new DeflateLevelCodec(DeflateOptimal, CompressionLevel.Optimal));
            Register(new DeflateLevelCodec(DeflateSmallest, CompressionLevel.SmallestSize));
            Register(new BrotliQualityCodec(BrotliQuality4, 4));
            Register(new BrotliQualityCodec(BrotliQuality6, 6));
            Register(new ZstdSharpLevelCodec(ZstdSharpLevel1, 1));
            Register(new ZstdSharpLevelCodec(ZstdSharpLevel9, 9));
            Register(new Lz4HighCompressionCodec());
#if NET11_0_OR_GREATER
            Register(new BclZstandardCodec(BclZstandardLevel1, 1));
            Register(new BclZstandardCodec(BclZstandardLevel3, 3));
            Register(new BclZstandardCodec(BclZstandardLevel9, 9));
#endif
            Register(RecordingCodec.Instance);
            _registered = true;
        }
    }

    /// <summary>Resolves a codec display name to its policy byte.</summary>
    internal static byte PolicyByteFor(string name)
    {
        foreach (var (codecName, policyByte) in All)
        {
            if (codecName == name)
                return policyByte;
        }

        throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown codec name.");
    }

    private static IReadOnlyList<(string, byte)> BuildAll()
    {
        var codecs = new List<(string, byte)>
        {
            ("None", (byte)FieldCompressionPolicy.None),
            ("Deflate", (byte)FieldCompressionPolicy.Deflate),
            ("Brotli", (byte)FieldCompressionPolicy.Brotli),
            ("Lz4", (byte)FieldCompressionPolicy.Lz4),
            ("Snappy", (byte)FieldCompressionPolicy.Snappy),
            ("Zstandard", (byte)FieldCompressionPolicy.Zstandard),
            ("Deflate-Optimal", DeflateOptimal),
            ("Deflate-Smallest", DeflateSmallest),
            ("Brotli-Q4", BrotliQuality4),
            ("Brotli-Q6", BrotliQuality6),
            ("ZstdSharp-L1", ZstdSharpLevel1),
            ("ZstdSharp-L9", ZstdSharpLevel9),
            ("Lz4-HC", Lz4HighCompression),
        };
#if NET11_0_OR_GREATER
        codecs.Add(("Bcl-Zstandard-L1", BclZstandardLevel1));
        codecs.Add(("Bcl-Zstandard-L3", BclZstandardLevel3));
        codecs.Add(("Bcl-Zstandard-L9", BclZstandardLevel9));
#endif
        return codecs;
    }

    private static void Register(IFieldCompressionCodec codec)
    {
        if (!CompressionCodecRegistry.TryGet(codec.PolicyByte, out _))
            CompressionCodecRegistry.Register(codec);
    }

    private static void TryRegister(Action register)
    {
        try
        {
            register();
        }
        catch (InvalidOperationException)
        {
            // Already registered by a module initialiser.
        }
    }

    private static byte[] ExactCopy(byte[] buffer, int length) => buffer.AsSpan(0, length).ToArray();

    private static void RequireLength(int written, int expected, string codec)
    {
        if (written != expected)
            throw new InvalidDataException($"{codec} decompressed {written} bytes; expected {expected}.");
    }

    private sealed class DeflateLevelCodec(byte policyByte, CompressionLevel level) : IFieldCompressionCodec
    {
        public byte PolicyByte { get; } = policyByte;

        public byte[] Compress(ReadOnlySpan<byte> raw)
        {
            using var output = new MemoryStream(raw.Length / 2 + 64);
            using (var deflate = new DeflateStream(output, level, leaveOpen: true))
                deflate.Write(raw);
            return output.ToArray();
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize)
        {
            var raw = new byte[originalSize];
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            deflate.ReadExactly(raw);
            return raw;
        }
    }

    private sealed class BrotliQualityCodec(byte policyByte, int quality) : IFieldCompressionCodec
    {
        private const int Window = 22;

        public byte PolicyByte { get; } = policyByte;

        public byte[] Compress(ReadOnlySpan<byte> raw)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(raw.Length));
            try
            {
                if (!BrotliEncoder.TryCompress(raw, scratch, out int written, quality, Window))
                    throw new InvalidOperationException("Brotli compression did not fit its bound.");
                return ExactCopy(scratch, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize)
        {
            var raw = new byte[originalSize];
            if (!BrotliDecoder.TryDecompress(compressed, raw, out int written))
                throw new InvalidDataException("Brotli block is corrupt.");
            RequireLength(written, originalSize, "Brotli");
            return raw;
        }
    }

    private sealed class ZstdSharpLevelCodec(byte policyByte, int level) : IFieldCompressionCodec
    {
        public byte PolicyByte { get; } = policyByte;

        public byte[] Compress(ReadOnlySpan<byte> raw)
        {
            using var compressor = new Compressor(level);
            return compressor.Wrap(raw).ToArray();
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize)
        {
            using var decompressor = new Decompressor();
            var raw = new byte[originalSize];
            RequireLength(decompressor.Unwrap(compressed, raw), originalSize, "ZstdSharp");
            return raw;
        }
    }

    private sealed class Lz4HighCompressionCodec : IFieldCompressionCodec
    {
        public byte PolicyByte => Lz4HighCompression;

        public byte[] Compress(ReadOnlySpan<byte> raw)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(LZ4Codec.MaximumOutputSize(raw.Length));
            try
            {
                int written = LZ4Codec.Encode(raw, scratch, LZ4Level.L09_HC);
                return ExactCopy(scratch, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize)
        {
            var raw = new byte[originalSize];
            RequireLength(LZ4Codec.Decode(compressed, raw), originalSize, "LZ4");
            return raw;
        }
    }

#if NET11_0_OR_GREATER
    /// <summary>The .NET 11 base class library Zstandard encoder, which net10.0 does not provide.</summary>
    private sealed class BclZstandardCodec(byte policyByte, int quality) : IFieldCompressionCodec
    {
        public byte PolicyByte { get; } = policyByte;

        public byte[] Compress(ReadOnlySpan<byte> raw)
        {
            byte[] scratch = ArrayPool<byte>.Shared.Rent(checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length)));
            try
            {
                using var encoder = new ZstandardEncoder(quality);
                var status = encoder.Compress(raw, scratch, out int consumed, out int written, isFinalBlock: true);
                if (status != OperationStatus.Done || consumed != raw.Length)
                    throw new InvalidOperationException($"Zstandard compression ended with {status}.");
                return ExactCopy(scratch, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize)
        {
            var raw = new byte[originalSize];
            using var decoder = new ZstandardDecoder();
            var status = decoder.Decompress(compressed, raw, out _, out int written);
            if (status != OperationStatus.Done)
                throw new InvalidDataException($"Zstandard decompression ended with {status}.");
            RequireLength(written, originalSize, "Zstandard");
            return raw;
        }
    }
#endif

    /// <summary>Stores blocks uncompressed and records each raw block handed to the codec.</summary>
    internal sealed class RecordingCodec : IFieldCompressionCodec
    {
        internal static RecordingCodec Instance { get; } = new();

        private readonly List<byte[]> _blocks = [];

        public byte PolicyByte => Recording;

        /// <summary>Returns and clears the recorded blocks.</summary>
        internal byte[][] Drain()
        {
            lock (_blocks)
            {
                var blocks = _blocks.ToArray();
                _blocks.Clear();
                return blocks;
            }
        }

        public byte[] Compress(ReadOnlySpan<byte> raw)
        {
            var copy = raw.ToArray();
            lock (_blocks)
                _blocks.Add(copy);
            return raw.ToArray();
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize)
        {
            RequireLength(compressed.Length, originalSize, "Recording");
            return compressed.ToArray();
        }
    }
}

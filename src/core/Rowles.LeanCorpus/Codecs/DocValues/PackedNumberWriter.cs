using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Writes numbers as their differences from the smallest, each with as many bits as the largest difference needs:
/// [minimum: int64] [bitsPerValue: byte] [packed differences, the lowest bits first].
/// </summary>
internal static class PackedNumberWriter
{
    private const int WordsAtOnce = 64;

    /// <summary>Writes the bits of doubles as whole numbers.</summary>
    internal static void Write(IBufferWriter<byte> writer, ReadOnlySpan<double> values)
        => Write(writer, MemoryMarshal.Cast<double, long>(values));

    internal static void Write(IBufferWriter<byte> writer, ReadOnlySpan<long> values)
    {
        long min = values.IsEmpty ? 0 : values[0];
        long max = min;
        foreach (long value in values)
        {
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }

        writer.WriteInt64(min);
        // The difference can be too large for a long, but not for a ulong, however far apart the two are.
        int bitsPerValue = 64 - BitOperations.LeadingZeroCount(unchecked((ulong)(max - min)));
        writer.WriteByte((byte)bitsPerValue);
        if (bitsPerValue > 0)
            WriteDifferences(writer, values, (ulong)min, bitsPerValue);
    }

    private static void WriteDifferences(IBufferWriter<byte> writer, ReadOnlySpan<long> values, ulong min, int bitsPerValue)
    {
        Span<byte> buffer = stackalloc byte[WordsAtOnce * sizeof(ulong)];
        int buffered = 0, used = 0;
        ulong word = 0;
        foreach (long value in values)
        {
            ulong difference = (ulong)value - min;
            word |= difference << used;
            used += bitsPerValue;
            if (used < 64)
                continue;

            BinaryPrimitives.WriteUInt64LittleEndian(buffer[buffered..], word);
            buffered += sizeof(ulong);
            if (buffered == buffer.Length)
            {
                writer.Write(buffer);
                buffered = 0;
            }

            used -= 64;
            // The bits that did not fit. A shift by 64 would do nothing instead of clearing the word.
            word = used == 0 ? 0 : difference >> (bitsPerValue - used);
        }

        writer.Write(buffer[..buffered]);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, word);
        writer.Write(buffer[..((used + 7) / 8)]);
    }
}

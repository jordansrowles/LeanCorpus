using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Bkd;

/// <summary>Reads and writes the points of number fields, a document and a value of 64 bits each, in blocks.</summary>
internal static class NumericPoints
{
    internal const int BytesPerPoint = sizeof(int) + sizeof(long);
    private const int PointsAtOnce = 256;

    /// <summary>Writes points as they are in a tree: the value, then the document.</summary>
    internal static void WriteValueFirst<T>(IBufferWriter<byte> writer, ReadOnlySpan<(T Value, int DocId)> points) where T : unmanaged
        => Write(writer, points, valueAt: 0, documentAt: sizeof(long));

    /// <summary>Writes points as they are in a list of values: the document, then the value.</summary>
    internal static void WriteDocumentFirst<T>(IBufferWriter<byte> writer, ReadOnlySpan<(T Value, int DocId)> points) where T : unmanaged
        => Write(writer, points, valueAt: sizeof(int), documentAt: 0);

    private static void Write<T>(IBufferWriter<byte> writer, ReadOnlySpan<(T Value, int DocId)> points, int valueAt, int documentAt) where T : unmanaged
    {
        Span<byte> buffer = stackalloc byte[PointsAtOnce * BytesPerPoint];
        while (!points.IsEmpty)
        {
            var block = points[..Math.Min(points.Length, PointsAtOnce)];
            for (int i = 0; i < block.Length; i++)
            {
                var target = buffer.Slice(i * BytesPerPoint, BytesPerPoint);
                BinaryPrimitives.WriteInt64LittleEndian(target[valueAt..], Unsafe.BitCast<T, long>(block[i].Value));
                BinaryPrimitives.WriteInt32LittleEndian(target[documentAt..], block[i].DocId);
            }

            writer.Write(buffer[..(block.Length * BytesPerPoint)]);
            points = points[block.Length..];
        }
    }

    /// <summary>
    /// Reads points from a list of values and adds them with the numbers that their documents have after merging. A
    /// document with a negative number is left out.
    /// </summary>
    internal static void ReadDocumentFirst<T>(IndexInput input, int count, ReadOnlySpan<int> docIdMap, List<(T Value, int DocId)> target) where T : unmanaged
    {
        Span<byte> buffer = stackalloc byte[PointsAtOnce * BytesPerPoint];
        target.EnsureCapacity(target.Count + count);
        while (count > 0)
        {
            var block = buffer[..(Math.Min(count, PointsAtOnce) * BytesPerPoint)];
            input.ReadBytes(block);
            count -= block.Length / BytesPerPoint;
            for (; !block.IsEmpty; block = block[BytesPerPoint..])
            {
                int docId = BinaryPrimitives.ReadInt32LittleEndian(block);
                if ((uint)docId < (uint)docIdMap.Length && docIdMap[docId] >= 0)
                    target.Add((Unsafe.BitCast<long, T>(BinaryPrimitives.ReadInt64LittleEndian(block[sizeof(int)..])), docIdMap[docId]));
            }
        }
    }
}

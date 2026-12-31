using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Writes multi-valued binary DocValues in a column-stride format (.dvb).
/// </summary>
internal static class BinaryDocValuesWriter
{
    internal const int MaximumFieldPayloadBytes = int.MaxValue - 1;

    public static void Write(
        string filePath,
        IReadOnlyCollection<KeyValuePair<string, IReadOnlyList<byte[]>?[]>> fields,
        int docCount,
        bool durable = false)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.Binary, durable, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, MultiValueColumn<ReadOnlyMemory<byte>>.From(values, docCount, static value => value));
        });
    }

    /// <summary>Writes the column that merging has collected.</summary>
    internal static void Write(string filePath, IReadOnlyCollection<KeyValuePair<string, MultiValueColumn<ReadOnlyMemory<byte>>>> fields)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.Binary, durable: false, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, values);
        });
    }

    internal static void WriteFieldBlock(IBufferWriter<byte> bw, string fieldName, MultiValueColumn<ReadOnlyMemory<byte>> column)
    {
        var (starts, allValues) = column.Flatten(sort: false);

        var byteOffsets = new int[allValues.Length + 1];
        long totalBytes = 0;
        for (int i = 0; i < allValues.Length; i++)
        {
            long nextTotalBytes = checked(totalBytes + allValues[i].Length);
            if (nextTotalBytes > MaximumFieldPayloadBytes)
            {
                throw new ArgumentException(
                    $"Binary DocValues field '{fieldName}' exceeds the maximum payload size of {MaximumFieldPayloadBytes} bytes.",
                    nameof(column));
            }

            byteOffsets[i] = checked((int)totalBytes);
            totalBytes = nextTotalBytes;
        }
        byteOffsets[^1] = checked((int)totalBytes);

        bw.WriteString(fieldName);
        bw.WriteInt32(column.DocumentCount);

        for (int i = 0; i < starts.Length; i++)
            bw.WriteInt32(starts[i]);

        bw.WriteInt32(allValues.Length);

        for (int i = 0; i < byteOffsets.Length; i++)
            bw.WriteInt32(byteOffsets[i]);

        foreach (var value in allValues)
            bw.Write(value.Span);
    }
}

using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Writes multi-valued 64-bit integer DocValues in a column-stride format (.dsnl).
/// </summary>
internal static class Int64SortedNumericDocValuesWriter
{
    public static void Write(
        string filePath,
        IReadOnlyCollection<KeyValuePair<string, IReadOnlyList<long>?[]>> fields,
        int docCount,
        bool durable = false)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.Int64SortedNumeric, durable, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, MultiValueColumn<long>.From(values, docCount));
        });
    }

    /// <summary>Writes the column that merging has collected.</summary>
    internal static void Write(string filePath, IReadOnlyCollection<KeyValuePair<string, MultiValueColumn<long>>> fields)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.Int64SortedNumeric, durable: false, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, values);
        });
    }

    private static void WriteFieldBlock(IBufferWriter<byte> bw, string fieldName, MultiValueColumn<long> column)
    {
        bw.WriteString(fieldName);
        bw.WriteInt32(column.DocumentCount);
        var (starts, values) = column.Flatten(sort: true);
        foreach (int start in starts)
            bw.WriteInt32(start);

        bw.WriteInt32(values.Length);
        PackedNumberWriter.Write(bw, values);
    }
}

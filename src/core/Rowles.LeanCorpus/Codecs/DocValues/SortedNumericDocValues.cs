using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Writes multi-valued numeric DocValues in a column-stride format (.dsn).
/// </summary>
internal static class SortedNumericDocValuesWriter
{
    public static void Write(
        string filePath,
        IReadOnlyCollection<KeyValuePair<string, IReadOnlyList<double>?[]>> fields,
        int docCount,
        bool durable = false)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.SortedNumeric, durable, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, MultiValueColumn<double>.From(values, docCount));
        });
    }

    /// <summary>Writes the column that merging has collected.</summary>
    internal static void Write(string filePath, IReadOnlyCollection<KeyValuePair<string, MultiValueColumn<double>>> fields)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.SortedNumeric, durable: false, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, values);
        });
    }

    private static void WriteFieldBlock(IBufferWriter<byte> bw, string fieldName, MultiValueColumn<double> column)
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

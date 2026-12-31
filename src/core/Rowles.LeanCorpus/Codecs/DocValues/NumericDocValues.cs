using System.Buffers;
using System.IO;
using System.Text;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Writes per-document numeric values in a compact column-stride format (.dvn).
/// Layout per field: [fieldName] [presenceByteCount: int32] [presenceBitmap: bytes if count > 0]
/// [docCount: int32] [minValue: int64] [bitsPerValue: byte] [packed values...].
/// A zero presence byte count means all documents are present.
/// </summary>
internal static class NumericDocValuesWriter
{
    public static void Write(
        string filePath,
        IReadOnlyCollection<KeyValuePair<string, double[]>> fields,
        int docCount,
        IReadOnlyDictionary<string, IReadOnlyCollection<int>>? presenceSets = null,
        bool durable = false)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.Numeric, durable, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
            {
                IReadOnlyCollection<int>? presenceSet = null;
                presenceSets?.TryGetValue(fieldName, out presenceSet);
                WriteFieldBlock(bodyOutput, fieldName, values, docCount, presenceSet);
            }
        });
    }

    internal static void WriteFieldBlock(
        IBufferWriter<byte> bw,
        string fieldName,
        ReadOnlySpan<double> values,
        int docCount,
        IReadOnlyCollection<int>? presenceSet = null)
    {
        bw.WriteString(fieldName);

        // Presence bitmap: 0 = all docs present (dense); > 0 = byte count of serialised bitmap.
        if (presenceSet is not null && presenceSet.Count < docCount)
        {
            WritePresenceBitmap(bw, presenceSet);
        }
        else
        {
            bw.WriteInt32(0); // all docs present
        }

        bw.WriteInt32(docCount);

        PackedNumberWriter.Write(bw, values[..docCount]);
    }

    private static void WritePresenceBitmap(IBufferWriter<byte> bw, IReadOnlyCollection<int> presenceSet)
    {
        var bitmap = new RoaringBitmap();
        foreach (int docId in presenceSet)
            bitmap.Add(docId);
        using var ms = new MemoryStream();
        using var bwt = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bitmap.Serialise(bwt);
        bwt.Flush();
        int bitmapLen = (int)ms.Length;
        bw.WriteInt32(bitmapLen);
        bw.WriteBytes(ms.GetBuffer(), 0, bitmapLen);
    }
}

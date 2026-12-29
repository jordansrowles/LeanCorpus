using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>
/// Writes multi-valued string DocValues in a column-stride format (.dss).
/// Values are explicitly deduplicated per document before ordinals are written,
/// so the reader exposes sorted distinct values for each document.
/// </summary>
internal static class SortedSetDocValuesWriter
{
    public static void Write(
        string filePath,
        IReadOnlyCollection<KeyValuePair<string, IReadOnlyList<string>?[]>> fields,
        int docCount,
        bool durable = false)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.SortedSet, durable, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, values, docCount);
        });
    }

    internal static void WriteFieldBlock(
        IBufferWriter<byte> bw,
        string fieldName,
        IReadOnlyList<string>?[] values,
        int docCount)
    {
        bw.WriteString(fieldName);
        bw.WriteInt32(docCount);

        // First pass: give each distinct value a provisional id in first-seen order and record
        // every document's ids in one flat buffer, duplicates included.
        var provisionalIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var terms = new List<string>();
        var starts = new int[docCount + 1];
        int[] ordinals = ArrayPool<int>.Shared.Rent(Math.Max(16, docCount));
        try
        {
            int rawCount = 0;
            for (int docId = 0; docId < docCount; docId++)
            {
                starts[docId] = rawCount;
                if ((uint)docId >= (uint)values.Length || values[docId] is not { Count: > 0 } source)
                    continue;

                for (int i = 0; i < source.Count; i++)
                {
                    string? value = source[i];
                    if (value is null)
                        continue;
                    if (!provisionalIds.TryGetValue(value, out int id))
                    {
                        id = terms.Count;
                        provisionalIds.Add(value, id);
                        terms.Add(value);
                    }

                    if (rawCount == ordinals.Length)
                        ordinals = Grow(ordinals, rawCount);
                    ordinals[rawCount++] = id;
                }
            }
            starts[docCount] = rawCount;

            // Ordinals follow ordinal string order, as before.
            string[] ordList = terms.ToArray();
            int[] ordinalOfProvisional = new int[ordList.Length];
            int[] provisionalOfOrdinal = new int[ordList.Length];
            for (int i = 0; i < provisionalOfOrdinal.Length; i++)
                provisionalOfOrdinal[i] = i;
            Array.Sort(ordList, provisionalOfOrdinal, StringComparer.Ordinal);
            for (int ordinal = 0; ordinal < provisionalOfOrdinal.Length; ordinal++)
                ordinalOfProvisional[provisionalOfOrdinal[ordinal]] = ordinal;

            // Second pass: map each document to sorted distinct ordinals and compact in place.
            // The write position never passes the read position, so the buffer can be reused.
            int totalOrdinals = 0;
            int rawStart = starts[0];
            for (int docId = 0; docId < docCount; docId++)
            {
                int rawEnd = starts[docId + 1];
                starts[docId] = totalOrdinals;
                int count = rawEnd - rawStart;
                if (count == 1)
                {
                    ordinals[totalOrdinals++] = ordinalOfProvisional[ordinals[rawStart]];
                }
                else if (count > 1)
                {
                    var document = ordinals.AsSpan(rawStart, count);
                    for (int i = 0; i < document.Length; i++)
                        document[i] = ordinalOfProvisional[document[i]];
                    document.Sort();
                    int previous = -1;
                    for (int i = 0; i < document.Length; i++)
                    {
                        int ordinal = document[i];
                        if (ordinal != previous)
                            ordinals[totalOrdinals++] = ordinal;
                        previous = ordinal;
                    }
                }

                rawStart = rawEnd;
            }
            starts[docCount] = totalOrdinals;

            bw.WriteInt32(ordList.Length);
            foreach (var value in ordList)
                bw.WriteString(value);

            for (int i = 0; i < starts.Length; i++)
                bw.WriteInt32(starts[i]);

            bw.WriteInt32(totalOrdinals);
            for (int i = 0; i < totalOrdinals; i++)
                bw.Write7BitEncodedInt(ordinals[i]);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ordinals);
        }
    }

    private static int[] Grow(int[] buffer, int used)
    {
        int[] larger = ArrayPool<int>.Shared.Rent(checked(buffer.Length * 2));
        buffer.AsSpan(0, used).CopyTo(larger);
        ArrayPool<int>.Shared.Return(buffer);
        return larger;
    }
}

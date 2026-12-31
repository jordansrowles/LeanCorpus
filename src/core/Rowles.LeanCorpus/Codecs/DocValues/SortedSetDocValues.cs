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
                WriteFieldBlock(bodyOutput, fieldName, MultiValueColumn<string>.From(values, docCount));
        });
    }

    /// <summary>Writes the column that merging has collected.</summary>
    internal static void Write(string filePath, IReadOnlyCollection<KeyValuePair<string, MultiValueColumn<string>>> fields)
    {
        CodecFileWriter.WriteAtomically(filePath, DocValuesCodecFiles.SortedSet, durable: false, bodyOutput =>
        {
            bodyOutput.WriteInt32(fields.Count);
            foreach (var (fieldName, values) in fields)
                WriteFieldBlock(bodyOutput, fieldName, values);
        });
    }

    internal static void WriteFieldBlock(IBufferWriter<byte> bw, string fieldName, MultiValueColumn<string> column)
    {
        bw.WriteString(fieldName);
        bw.WriteInt32(column.DocumentCount);

        // A word gets a number when it is first seen, so that each value is looked up once.
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstSeen = new List<string>();
        var written = new int[column.ValueCount];
        int read = 0;
        for (int docId = 0; docId < column.DocumentCount; docId++)
        {
            foreach (string value in column[docId])
            {
                int number = -1;
                if (value is not null && !numbers.TryGetValue(value, out number))
                {
                    number = firstSeen.Count;
                    numbers.Add(value, number);
                    firstSeen.Add(value);
                }

                written[read++] = number;
            }
        }

        string[] terms = [.. firstSeen];
        int[] numbersInOrder = [.. Enumerable.Range(0, terms.Length)];
        Array.Sort(terms, numbersInOrder, StringComparer.Ordinal);
        var ordinals = new int[terms.Length];
        for (int i = 0; i < terms.Length; i++)
            ordinals[numbersInOrder[i]] = i;

        bw.WriteInt32(terms.Length);
        foreach (string term in terms)
            bw.WriteString(term);

        // The ordinals of a document rise, and each is there once. They never pass the numbers that are still to be read.
        read = 0;
        int count = 0;
        for (int docId = 0; docId < column.DocumentCount; docId++)
        {
            bw.WriteInt32(count);
            int first = count;
            for (int end = read + column[docId].Length; read < end; read++)
            {
                if (written[read] >= 0)
                    written[count++] = ordinals[written[read]];
            }

            var document = written.AsSpan(first, count - first);
            document.Sort();
            count = first + RemoveRepeated(document);
        }

        bw.WriteInt32(count);
        bw.WriteInt32(count);
        foreach (int ordinal in written.AsSpan(0, count))
            bw.Write7BitEncodedInt(ordinal);
    }

    /// <summary>Moves the different numbers of a sorted list to its front. Returns how many there are.</summary>
    private static int RemoveRepeated(Span<int> sorted)
    {
        int kept = 0;
        foreach (int value in sorted)
        {
            if (kept == 0 || sorted[kept - 1] != value)
                sorted[kept++] = value;
        }

        return kept;
    }
}

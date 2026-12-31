using System.Buffers;
using System.Numerics;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer.Columns;

/// <summary>Writes the numeric sidecars from the exclusively owned flush snapshot.</summary>
internal static class NumericColumnWriter
{
    internal static void Write(DwptFlushSnapshot source, string path, int docCount, int leafSize)
    {
        if (source.NumericColumns.Count > 0)
        {
            var points = Points(source.NumericColumns);
            NumericIndexCodec.WriteDouble(path + ".num", points);
            SegmentFlusher.AddCompanionPoints(source.NumericExtraPoints, points, docCount);
            BKDWriter.Write(path + ".bkd", points, leafSize);
            WriteValues(path + ".dvn", DocValuesCodecFiles.Numeric, path + ".dsn", DocValuesCodecFiles.SortedNumeric,
                source.NumericColumns, docCount, NumericDocValuesWriter.WriteFieldBlock, PackedNumberWriter.Write);
        }

        if (source.Int64Columns.Count > 0)
        {
            var points = Points(source.Int64Columns);
            NumericIndexCodec.WriteInt64(path + ".numl", points);
            SegmentFlusher.AddCompanionPoints(source.Int64ExtraPoints, points, docCount);
            Int64BKDWriter.Write(path + ".bkdl", points, leafSize);
            WriteValues(path + ".dvnl", DocValuesCodecFiles.Int64, path + ".dsnl", DocValuesCodecFiles.Int64SortedNumeric,
                source.Int64Columns, docCount, Int64DocValuesWriter.WriteFieldBlock, PackedNumberWriter.Write);
        }
    }

    private static Dictionary<string, List<(T Value, int DocId)>> Points<T>(
        Dictionary<string, NumericColumn<T>> columns) where T : unmanaged, INumber<T>
    {
        var fields = new Dictionary<string, List<(T, int)>>(columns.Count, StringComparer.Ordinal);
        foreach (var (field, column) in columns)
        {
            var points = new List<(T, int)>(column.Count);
            for (int row = 0; row < column.Count; row++)
                points.Add((column.Last(row), column.Documents[row]));
            fields.Add(field, points);
        }
        return fields;
    }

    private delegate void WriteScalar<T>(IBufferWriter<byte> output, string field,
        ReadOnlySpan<T> values, int docCount, IReadOnlyCollection<int>? presence);

    private delegate void WritePacked<T>(IBufferWriter<byte> output, ReadOnlySpan<T> values);

    private static void WriteValues<T>(string path, CodecFileDescriptor descriptor,
        string sortedPath, CodecFileDescriptor sortedDescriptor, Dictionary<string, NumericColumn<T>> columns,
        int docCount, WriteScalar<T> writeScalar, WritePacked<T> writePacked)
        where T : unmanaged, INumber<T>
    {
        int count = 0;
        foreach (var column in columns.Values)
            if (column.DocValues is not null)
                count++;
        if (count == 0)
            return;

        CodecFileWriter.WriteAtomically(path, descriptor, durable: false, output =>
        {
            output.WriteInt32(count);
            foreach (var (field, indexed) in columns)
            {
                if (indexed.DocValues is not { } column)
                    continue;

                var dense = column.DenseValues(docCount);
                if (!dense.IsEmpty)
                {
                    writeScalar(output, field, dense, docCount, null);
                    continue;
                }

                var scratch = ArrayPool<T>.Shared.Rent(docCount);
                try
                {
                    var values = scratch.AsSpan(0, docCount);
                    column.CopyLastValues(values);
                    writeScalar(output, field, values, docCount, column.Documents);
                }
                finally
                {
                    ArrayPool<T>.Shared.Return(scratch);
                }
            }
        });

        // The scalar index, BKD and scalar DocValues all need the last input value.
        // Sort repeated values only after those files have consumed the original order.
        CodecFileWriter.WriteAtomically(sortedPath, sortedDescriptor, durable: false, output =>
        {
            output.WriteInt32(count);
            foreach (var (field, indexed) in columns)
            {
                if (indexed.DocValues is not { } column)
                    continue;

                output.WriteString(field);
                output.WriteInt32(docCount);
                int row = 0;
                for (int document = 0; document < docCount; document++)
                {
                    output.WriteInt32(row == column.Count ? column.Values.Length : column.Start(row));
                    if (row < column.Count && column.Documents[row] == document)
                        row++;
                }
                output.WriteInt32(column.Values.Length);
                output.WriteInt32(column.Values.Length);
                column.SortValues();
                writePacked(output, column.Values);
            }
        });
    }
}

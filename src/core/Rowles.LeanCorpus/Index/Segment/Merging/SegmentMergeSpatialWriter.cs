using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using MergeDocument = Rowles.LeanCorpus.Index.Segment.Merging.SegmentMergeDocumentMap.MergeDocument;

namespace Rowles.LeanCorpus.Index.Segment.Merging;

/// <summary>Owns spatial remapping and codec output.</summary>
internal static class SegmentMergeSpatialWriter
{
    internal sealed class State : IDisposable
    {
        internal int TotalDocs { get; }
        internal Dictionary<string, PackedBkdFieldBuffer> PackedBkdFields { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, ShapeDocValuesFieldBuffer> ShapeDocValuesFields { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, Dictionary<string, ShapeDocValuesFieldMetadata>> ShapeDocValuesMetadataBySegment { get; } = new(StringComparer.Ordinal);

        internal IReadOnlyList<SpatialFieldInfo> MergedFields { get; }

        internal State(int totalDocs, IReadOnlyList<SpatialFieldInfo> mergedFields)
        {
            TotalDocs = totalDocs;
            MergedFields = mergedFields;
        }

        public void Dispose()
        {
            foreach (var buffer in PackedBkdFields.Values) buffer.Dispose();
            PackedBkdFields.Clear();
            foreach (var buffer in ShapeDocValuesFields.Values) buffer.Dispose();
            ShapeDocValuesFields.Clear();
        }
    }

    internal static void AccumulateSource(SegmentMergeDocumentMap.Source source, State ctx)
    {
        var (segInfo, docIdMap, reader) = source;
        if (segInfo.HasNothingToKeep)
            return;
        // Dimensions, coordinate kinds and cross-file coverage were proven by the planner.
        var packedFieldNames = reader.GetPackedBkdFieldNames();
        IReadOnlyList<string> shapeDocValuesFieldNames = reader.GetShapeDocValuesFieldNames();
        var shapeDocValuesFields = new Dictionary<string, ShapeDocValuesFieldMetadata>(
            shapeDocValuesFieldNames.Count, StringComparer.Ordinal);
        if (shapeDocValuesFieldNames.Count > 0)
            reader.ValidateShapeDocValuesChecksum();
        foreach (string shapeFieldName in shapeDocValuesFieldNames)
        {
            if (SpatialPointFieldCompatibility.IsDroppedByMerge(segInfo, shapeFieldName, ctx.MergedFields))
                continue;
            if (!reader.TryGetShapeDocValuesFieldMetadata(shapeFieldName, out ShapeDocValuesFieldMetadata shapeMetadata))
                throw new InvalidDataException($"Shape DocValues field '{shapeFieldName}' disappeared during merge.");
            if (!ctx.ShapeDocValuesFields.TryGetValue(shapeFieldName, out ShapeDocValuesFieldBuffer? shapeBuffer))
            {
                shapeBuffer = new ShapeDocValuesFieldBuffer(shapeFieldName, shapeMetadata.Kind);
                ctx.ShapeDocValuesFields.Add(shapeFieldName, shapeBuffer);
            }
            shapeDocValuesFields.Add(shapeFieldName, shapeMetadata);
        }
        ctx.ShapeDocValuesMetadataBySegment.Add(segInfo.SegmentId, shapeDocValuesFields);
        if (packedFieldNames.Count > 0)
            reader.ValidatePackedBkdChecksum();
        foreach (var packedFieldName in packedFieldNames)
        {
            if (SpatialPointFieldCompatibility.IsDroppedByMerge(segInfo, packedFieldName, ctx.MergedFields))
                continue;
            if (!reader.TryGetPackedBkdFieldMetadata(packedFieldName, out var metadata))
                throw new InvalidDataException($"Packed BKD field '{packedFieldName}' disappeared during merge.");
            if (!ctx.PackedBkdFields.TryGetValue(packedFieldName, out var packedBuffer))
            {
                packedBuffer = new PackedBkdFieldBuffer(metadata.Config);
                ctx.PackedBkdFields.Add(packedFieldName, packedBuffer);
            }
            var collector = new PackedBkdMergeVisitor(docIdMap, packedBuffer);
            reader.IntersectPackedBkd(packedFieldName, ref collector);
        }
    }

    internal static void CopyDocument(MergeDocument document, int newDocId, State ctx)
    {
        if (!ctx.ShapeDocValuesMetadataBySegment.TryGetValue(
                document.Segment.SegmentId,
                out Dictionary<string, ShapeDocValuesFieldMetadata>? shapeFields))
            return;

        foreach ((string shapeFieldName, ShapeDocValuesFieldMetadata _) in shapeFields)
        {
            if (!document.Reader.TryGetShapeDocValuesRecordMetadata(
                    shapeFieldName,
                    document.OldDocId,
                    out ShapeDocValuesRecordMetadata record))
                continue;
            document.Reader.ValidateShapeDocValuesRecord(shapeFieldName, document.OldDocId);
            byte[] rawRecord = document.Reader.ReadShapeDocValuesRecordBytes(shapeFieldName, document.OldDocId);
            ctx.ShapeDocValuesFields[shapeFieldName].AppendRawRecord(
                newDocId,
                record.ValueCount,
                record.PrimitiveCount,
                rawRecord);
        }
    }

    internal static void Write(SegmentMergePlan plan, SegmentMergeDocValuesWriter.State columns, State ctx, int maxLeafSize,
        Action? checkpoint = null)
    {
        WriteBkdTree(columns, plan.BasePath, maxLeafSize);
        checkpoint?.Invoke();
        WritePackedBkdTree(ctx, plan.BasePath);
        checkpoint?.Invoke();
        WriteShapeDocValues(ctx, plan.BasePath);
    }

    private static void WriteBkdTree(SegmentMergeDocValuesWriter.State ctx, string basePath, int maxLeafSize)
    {
        if (ctx.NumericFields.Count > 0)
        {
            var bkdData = new Dictionary<string, List<(double Value, int DocId)>>(StringComparer.Ordinal);
            foreach (var (field, values) in ctx.NumericFields)
            {
                var points = new List<(double Value, int DocId)>(values.Count);
                foreach (var (docId, value) in values)
                    points.Add((value, docId));
                bkdData[field] = points;
            }
            AddCompanionPoints(ctx.NumericFields, ctx.SortedNumericDocValues, ctx.NumericCompanionPoints, ctx.GeoCoordinateFields, bkdData);
            BKDWriter.Write(basePath + ".bkd", bkdData, maxLeafSize);
        }

        if (ctx.Int64Fields.Count > 0)
        {
            var int64BkdData = new Dictionary<string, List<(long Value, int DocId)>>(StringComparer.Ordinal);
            foreach (var (field, values) in ctx.Int64Fields)
            {
                var points = new List<(long Value, int DocId)>(values.Count);
                foreach (var (docId, value) in values)
                    points.Add((value, docId));
                int64BkdData[field] = points;
            }
            AddCompanionPoints(ctx.Int64Fields, ctx.Int64SortedDocValues, ctx.Int64CompanionPoints, ctx.GeoCoordinateFields, int64BkdData);
            Int64BKDWriter.Write(basePath + ".bkdl", int64BkdData, maxLeafSize);
        }
    }

    /// <summary>
    /// Writes the earlier values of repeated numeric fields as companion points (ADR065). A document keeps the
    /// companion points copied from its source segment, which are complete even when only some of its values have doc
    /// values. A document without any takes them from its multi-valued doc values, less one occurrence of its scalar
    /// value, which repairs segments written before companion points existed.
    /// </summary>
    private static void AddCompanionPoints<T>(
        Dictionary<string, Dictionary<int, T>> scalarFields,
        Dictionary<string, IReadOnlyList<T>?[]> multiValued,
        Dictionary<string, List<(int DocId, T Value)>> copied,
        HashSet<string> geoCoordinateFields,
        Dictionary<string, List<(T Value, int DocId)>> bkdData)
        where T : struct
    {
        var comparer = EqualityComparer<T>.Default;
        foreach (var (field, scalarValues) in scalarFields)
        {
            var points = new List<(T Value, int DocId)>();
            var copiedDocuments = new HashSet<int>();
            if (copied.TryGetValue(field, out var copiedPoints))
            {
                foreach (var (docId, value) in copiedPoints)
                {
                    points.Add((value, docId));
                    copiedDocuments.Add(docId);
                }
            }

            // The coordinates of a point keep only the last point, as its other half would be missing.
            if (!geoCoordinateFields.Contains(field) && multiValued.TryGetValue(field, out var columns))
            {
                for (int docId = 0; docId < columns.Length; docId++)
                {
                    if (columns[docId] is not { Count: > 1 } values || copiedDocuments.Contains(docId)
                        || !scalarValues.TryGetValue(docId, out T last))
                        continue;
                    bool skippedLast = false;
                    foreach (T value in values)
                    {
                        if (!skippedLast && comparer.Equals(value, last))
                        {
                            skippedLast = true;
                            continue;
                        }
                        points.Add((value, docId));
                    }
                }
            }

            if (points.Count > 0)
                bkdData[NumericPointFields.Companion(field)] = points;
        }
    }

    private static void WritePackedBkdTree(State ctx, string basePath)
    {
        if (ctx.PackedBkdFields.Count > 0)
            PackedBkdWriter.Write(
                basePath + ".pbkd",
                ctx.PackedBkdFields,
                PackedBkdBuildOptions.Default with { SpillDirectory = Path.GetDirectoryName(basePath) });
    }

    private static void WriteShapeDocValues(State ctx, string basePath)
    {
        if (ctx.ShapeDocValuesFields.Count > 0)
            ShapeDocValuesWriter.Write(basePath + ".dvg", ctx.TotalDocs, ctx.ShapeDocValuesFields);
    }

    private readonly struct PackedBkdMergeVisitor(int[] docIdMap, PackedBkdFieldBuffer destination) : IPackedBkdIntersectVisitor
    {
        public PackedBkdCellRelation Compare(ReadOnlySpan<byte> minimum, ReadOnlySpan<byte> maximum)
            => PackedBkdCellRelation.Crosses;

        public void Visit(int docId)
            => throw new InvalidDataException("Packed BKD merge expected value payloads for every point.");

        public void Visit(int docId, ReadOnlySpan<byte> packedValue)
        {
            if ((uint)docId >= (uint)docIdMap.Length)
                throw new InvalidDataException("Packed BKD merge encountered an out-of-range document ID.");
            int remapped = docIdMap[docId];
            if (remapped >= 0)
                destination.Append(packedValue, remapped);
        }
    }

}

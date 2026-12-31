using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Search.Spatial.Internal;

namespace Rowles.LeanCorpus.Index.Indexer;

internal sealed partial class DocumentsWriterPerThread
{
    /// <summary>Adds one already encoded packed BKD value to a DWPT-owned field buffer.</summary>
    internal void AddPackedBkdValue(string fieldName, PackedBkdConfig config, ReadOnlySpan<byte> packedValue, int docId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (!PackedBkdFields.TryGetValue(fieldName, out var buffer))
        {
            buffer = new PackedBkdFieldBuffer(config, _shapePrimitivePool);
            PackedBkdFields.Add(fieldName, buffer);
            FieldNames.Add(fieldName);
            Interlocked.Add(ref _packedBkdAllocatedBytes, buffer.AllocatedBytes);
        }
        else if (buffer.Config != config)
        {
            throw new InvalidOperationException($"Packed BKD field '{fieldName}' was indexed with inconsistent dimensions or encoding.");
        }

        long before = buffer.AllocatedBytes;
        buffer.Append(packedValue, docId);
        long after = buffer.AllocatedBytes;
        if (after != before)
            Interlocked.Add(ref _packedBkdAllocatedBytes, after - before);
    }

    internal void RegisterSpatialField(string fieldName, SpatialFieldKind kind)
    {
        if (SpatialFieldKinds.TryGetValue(fieldName, out SpatialFieldKind existing))
        {
            if (existing != kind)
                throw new InvalidOperationException($"Spatial field '{fieldName}' was registered as both '{existing}' and '{kind}'.");
            return;
        }

        SpatialFieldKinds.Add(fieldName, kind);
        _estimatedRamBytes += checked((fieldName.Length * 2L) + 48);
    }

    private void OnPreparedSpatialCapacityChanged(long delta)
    {
        Interlocked.Add(ref _preparedSpatialAllocatedBytes, delta);
        if (delta <= 0 || _config.RamPerThreadHardLimitMB <= 0)
            return;

        long hardLimit = (long)(_config.RamPerThreadHardLimitMB * 1024 * 1024);
        if (EstimatedRamBytes <= hardLimit)
            return;

        Interlocked.Add(ref _preparedSpatialAllocatedBytes, -delta);
        throw new InvalidOperationException(
            $"Prepared spatial values would exceed the per-thread RAM hard limit of {_config.RamPerThreadHardLimitMB} MB.");
    }

    private static uint NextShapeValueOrdinal(ref Dictionary<string, uint>? ordinals, string fieldName)
    {
        ordinals ??= new Dictionary<string, uint>(StringComparer.Ordinal);
        if (!ordinals.TryGetValue(fieldName, out uint next))
        {
            ordinals.Add(fieldName, 1);
            return 0;
        }

        if (next > ShapePrimitiveCodec.MaximumValueOrdinal)
            throw new ArgumentOutOfRangeException(nameof(fieldName), "A document contains more shape values than the 26-bit ordinal can represent.");
        ordinals[fieldName] = next + 1;
        return next;
    }

    private void IndexPreparedShape(
        string fieldName,
        SpatialFieldKind fieldKind,
        ReadOnlyMemory<byte> packedPrimitives,
        int docId)
    {
        ReadOnlySpan<byte> values = packedPrimitives.Span;
        if (values.Length == 0 || values.Length % ShapePrimitiveCodec.PackedValueLength != 0)
            throw new InvalidDataException("Prepared shape primitive bytes are empty or have an invalid length.");

        PackedBkdConfig config = PackedBkdConfig.Shape7D4Indexed(_config.BKDMaxLeafSize);
        for (int offset = 0; offset < values.Length; offset += ShapePrimitiveCodec.PackedValueLength)
        {
            ReadOnlySpan<byte> packedValue = values.Slice(offset, ShapePrimitiveCodec.PackedValueLength);
            ShapePrimitiveCodec.Decode(packedValue, fieldKind);
            AddPackedBkdValue(fieldName, config, packedValue, docId);
        }
    }

    private void DisposePackedBkdFields()
    {
        foreach (var buffer in PackedBkdFields.Values)
            buffer.Dispose();
        PackedBkdFields.Clear();
        Volatile.Write(ref _packedBkdAllocatedBytes, 0);
    }

    private void DisposeShapeDocValuesFields()
    {
        foreach (ShapeDocValuesFieldBuffer buffer in ShapeDocValuesFields.Values)
            buffer.Dispose();
        ShapeDocValuesFields.Clear();
        Volatile.Write(ref _shapeDocValuesAllocatedBytes, 0);
    }

    private void AddShapeDocValuesValue(
        PreparedShapeValue prepared,
        int documentId,
        ReadOnlySpan<byte> packedPrimitives)
    {
        if (!prepared.StoreDocValues)
            return;

        if (!ShapeDocValuesFields.TryGetValue(prepared.FieldName, out ShapeDocValuesFieldBuffer? buffer))
        {
            buffer = new ShapeDocValuesFieldBuffer(prepared.FieldName, prepared.FieldKind, _shapePrimitivePool);
            ShapeDocValuesFields.Add(prepared.FieldName, buffer);
        }
        else if (buffer.Kind != prepared.FieldKind)
        {
            throw new InvalidOperationException(
                $"Shape DocValues field '{prepared.FieldName}' was indexed with inconsistent coordinate systems.");
        }

        long before = buffer.AllocatedBytes;
        buffer.AppendValue(documentId, prepared.ValueOrdinal, packedPrimitives);
        long after = buffer.AllocatedBytes;
        if (after != before)
            Interlocked.Add(ref _shapeDocValuesAllocatedBytes, after - before);
    }

    /// <summary>Whether a field of the document has another kind in this buffer.</summary>
    /// <param name="doc">The document to compare with the buffer.</param>
    /// <param name="holdsAll">Whether the buffer already holds every spatial field of the document with its kind.</param>
    internal bool HoldsOtherSpatialKind(LeanDocument doc, out bool holdsAll)
    {
        holdsAll = true;
        IReadOnlyList<IField> fields = doc.Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            if (!TryGetSpatialKind(fields[i], out SpatialFieldKind kind))
                continue;
            if (!SpatialFieldKinds.TryGetValue(fields[i].Name, out SpatialFieldKind held))
                holdsAll = false;
            else if (held != kind)
            {
                holdsAll = false;
                return true;
            }
        }
        return false;
    }

    private void EnsureBufferedSpatialKinds(LeanDocument doc)
    {
        if (HoldsOtherSpatialKind(doc, out _))
            throw new InvalidOperationException("The buffer holds another kind of spatial value in a field of the document.");
    }

    private static void ValidateSpatialFieldKinds(LeanDocument doc)
    {
        for (int i = 0; i < doc.Fields.Count; i++)
        {
            IField currentField = doc.Fields[i];
            if (!TryGetSpatialKind(currentField, out SpatialFieldKind kind))
                continue;

            string fieldName = currentField.Name;
            for (int j = 0; j < i; j++)
            {
                if (doc.Fields[j].Name == fieldName
                    && TryGetSpatialKind(doc.Fields[j], out SpatialFieldKind earlierKind)
                    && earlierKind != kind)
                    throw new InvalidOperationException($"Spatial field '{fieldName}' has {earlierKind} and {kind} values in one document.");
            }

            if (TryGetShapeDocValues(currentField, out bool storeDocValues))
            {
                for (int j = 0; j < i; j++)
                {
                    IField earlierField = doc.Fields[j];
                    if (earlierField.Name == fieldName
                        && TryGetShapeDocValues(earlierField, out bool earlierStoreDocValues)
                        && earlierStoreDocValues != storeDocValues)
                        throw new InvalidOperationException(
                            $"Shape field '{fieldName}' uses conflicting StoreDocValues settings within one document.");
                }
            }
        }
    }

    private static bool TryGetShapeDocValues(IField field, out bool storeDocValues)
    {
        switch (field)
        {
            case LatLonShapeField geoShape:
                storeDocValues = geoShape.StoreDocValues;
                return true;
            case XYShapeField xyShape:
                storeDocValues = xyShape.StoreDocValues;
                return true;
            default:
                storeDocValues = false;
                return false;
        }
    }

    internal static bool TryGetSpatialKind(IField field, out SpatialFieldKind kind)
    {
        switch (field)
        {
            case GeoPointField:
                kind = SpatialFieldKind.GeoPoint;
                return true;
            case XYPointField:
                kind = SpatialFieldKind.XYPoint;
                return true;
            case LatLonShapeField:
                kind = SpatialFieldKind.GeoShape;
                return true;
            case XYShapeField:
                kind = SpatialFieldKind.XYShape;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>Prepares every shape value before document buffers are mutated.</summary>
    internal PreparedSpatialDocument? PrepareSpatialShapes(LeanDocument doc)
    {
        PreparedSpatialDocument? prepared = null;
        Dictionary<string, uint>? ordinals = null;
        try
        {
            for (int fieldIndex = 0; fieldIndex < doc.Fields.Count; fieldIndex++)
            {
                switch (doc.Fields[fieldIndex])
                {
                    case LatLonShapeField geoShape:
                    {
                        uint ordinal = NextShapeValueOrdinal(ref ordinals, geoShape.Name);
                        prepared ??= new PreparedSpatialDocument(OnPreparedSpatialCapacityChanged, _shapePrimitivePool);
                        EncodedShapePrimitiveSink sink = prepared.CreateSink(SpatialFieldKind.GeoShape);
                        ShapeTessellator.TessellateGeo(geoShape.Geometry, ordinal, sink);
                        prepared.AddValue(fieldIndex, geoShape.Name, SpatialFieldKind.GeoShape, ordinal, geoShape.StoreDocValues, sink);
                        break;
                    }
                    case XYShapeField xyShape:
                    {
                        uint ordinal = NextShapeValueOrdinal(ref ordinals, xyShape.Name);
                        prepared ??= new PreparedSpatialDocument(OnPreparedSpatialCapacityChanged, _shapePrimitivePool);
                        EncodedShapePrimitiveSink sink = prepared.CreateSink(SpatialFieldKind.XYShape);
                        ShapeTessellator.TessellateXY(xyShape.Geometry, ordinal, sink);
                        prepared.AddValue(fieldIndex, xyShape.Name, SpatialFieldKind.XYShape, ordinal, xyShape.StoreDocValues, sink);
                        break;
                    }
                }
            }

            return prepared;
        }
        catch
        {
            prepared?.Dispose();
            throw;
        }
    }

    internal PreparedSpatialDocument?[] PrepareSpatialShapes(IReadOnlyList<LeanDocument> documents)
    {
        var prepared = new PreparedSpatialDocument?[documents.Count];
        try
        {
            for (int i = 0; i < documents.Count; i++)
                prepared[i] = PrepareSpatialShapes(documents[i]);
            return prepared;
        }
        catch
        {
            foreach (PreparedSpatialDocument? item in prepared)
                item?.Dispose();
            throw;
        }
    }

    private static PreparedShapeValue GetPreparedSpatialShape(
        PreparedSpatialDocument? preparedSpatialShapes,
        int fieldIndex)
    {
        if (preparedSpatialShapes is not null)
        {
            foreach (PreparedShapeValue prepared in preparedSpatialShapes.Values)
                if (prepared.FieldIndex == fieldIndex)
                    return prepared;
        }
        throw new InvalidDataException("A shape field reached DWPT mutation without an owned encoded primitive value.");
    }

    private static PreparedSpatialDocument GetPreparedSpatialDocument(PreparedSpatialDocument? preparedSpatialShapes)
        => preparedSpatialShapes ?? throw new InvalidDataException("A shape field reached DWPT mutation without a prepared document.");
}

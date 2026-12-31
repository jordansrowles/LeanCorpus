namespace Rowles.LeanCorpus.Index.Segment;

internal enum SpatialPointFieldResolution : byte
{
    None,
    GeoPoint,
    XYPoint,
    LegacyGeo,
    OtherSpatial
}

/// <summary>Centralises the semantic and physical admission rules for Geo and XY point fields.</summary>
internal static class SpatialPointFieldCompatibility
{
    internal static SpatialPointFieldResolution Resolve(SegmentInfo info, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(info);
        return ResolveExplicit(info.SpatialFields, fieldName);
    }

    /// <summary>
    /// Gets a field's kind without opening the segment. Older segments record only the two coordinate fields of a Geo point.
    /// </summary>
    internal static bool TryGetKind(SegmentInfo info, string fieldName, out SpatialFieldKind kind)
    {
        foreach (SpatialFieldInfo field in info.SpatialFields)
        {
            if (string.Equals(field.FieldName, fieldName, StringComparison.Ordinal))
            {
                kind = field.Kind;
                return true;
            }
        }

        kind = SpatialFieldKind.GeoPoint;
        return info.FieldNames.Contains(fieldName + "_lat") && info.FieldNames.Contains(fieldName + "_lon");
    }

    /// <summary>
    /// Whether a merge leaves out everything a source segment records for a spatial field, because no document it keeps
    /// has a value in it.
    /// </summary>
    internal static bool IsDroppedByMerge(SegmentInfo source, string fieldName, IReadOnlyList<SpatialFieldInfo> mergedFields)
    {
        SpatialFieldInfo? recorded = source.SpatialFields.Find(field => string.Equals(field.FieldName, fieldName, StringComparison.Ordinal));
        return recorded is not null
            && !mergedFields.Any(field => field.Kind == recorded.Kind && string.Equals(field.FieldName, fieldName, StringComparison.Ordinal));
    }

    internal static SpatialPointFieldResolution Resolve(SegmentDescriptor info, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(info);
        return ResolveExplicit(info.SpatialFields, fieldName);
    }

    internal static SpatialPointFieldResolution Resolve(SegmentReader reader, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(fieldName);

        SpatialPointFieldResolution explicitResolution = ResolveExplicit(reader.Info.SpatialFields, fieldName);
        if (explicitResolution != SpatialPointFieldResolution.None)
            return explicitResolution;

        return reader.HasNumericField(fieldName + "_lat") && reader.HasNumericField(fieldName + "_lon")
            ? SpatialPointFieldResolution.LegacyGeo
            : SpatialPointFieldResolution.None;
    }

    internal static bool TryGetCompatiblePackedField(
        SegmentReader reader,
        string fieldName,
        SpatialFieldKind expectedKind,
        out PackedBkdFieldMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(fieldName);
        if (expectedKind is not (SpatialFieldKind.GeoPoint or SpatialFieldKind.XYPoint))
            throw new ArgumentOutOfRangeException(nameof(expectedKind), expectedKind, "A packed point query requires a point field kind.");

        SpatialPointFieldResolution expectedResolution = expectedKind == SpatialFieldKind.GeoPoint
            ? SpatialPointFieldResolution.GeoPoint
            : SpatialPointFieldResolution.XYPoint;
        if (Resolve(reader, fieldName) != expectedResolution
            || !reader.TryGetPackedBkdFieldMetadata(fieldName, out metadata)
            || !HasCompatiblePointLayout(metadata))
        {
            metadata = default;
            return false;
        }

        return true;
    }

    internal static bool HasCompatiblePointLayout(PackedBkdFieldMetadata metadata)
        => metadata.Config.Dimensions == 2
            && metadata.Config.IndexedDimensions == 2
            && metadata.Config.BytesPerDimension == PackedBkdConfig.FixedBytesPerDimension;

    private static SpatialPointFieldResolution ResolveExplicit(
        IReadOnlyList<SpatialFieldInfo> spatialFields,
        string fieldName)
    {
        ArgumentNullException.ThrowIfNull(fieldName);
        // Asked for each document of a distance sort, so without an enumerator.
        for (int i = 0; i < spatialFields.Count; i++)
        {
            SpatialFieldInfo spatialField = spatialFields[i];
            if (!string.Equals(spatialField.FieldName, fieldName, StringComparison.Ordinal))
                continue;

            return spatialField.Kind switch
            {
                SpatialFieldKind.GeoPoint => SpatialPointFieldResolution.GeoPoint,
                SpatialFieldKind.XYPoint => SpatialPointFieldResolution.XYPoint,
                _ => SpatialPointFieldResolution.OtherSpatial
            };
        }

        return SpatialPointFieldResolution.None;
    }
}

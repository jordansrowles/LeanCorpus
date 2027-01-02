using Rowles.LeanCorpus.Search.Geo.Internal;
using Rowles.LeanCorpus.Search.Searcher.Internal;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private static void ExecuteGeoBoundingBoxQuery(GeoBoundingBoxQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!TryCreateGeoBounds(query.MinLat, query.MaxLat, query.MinLon, query.MaxLon, out GeoQueryBounds bounds))
            return;

        SpatialPointFieldResolution resolution = SpatialPointFieldCompatibility.Resolve(reader, query.Field);
        if (resolution is not (SpatialPointFieldResolution.GeoPoint or SpatialPointFieldResolution.LegacyGeo))
            return;

        bool hasPackedField = SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
            reader, query.Field, SpatialFieldKind.GeoPoint, out _);
        var matched = new RoaringBitmap();
        var documentIds = new List<int>();

        if (hasPackedField)
            CollectPackedGeoBounds(reader, query.Field, bounds, matched, documentIds);

        // A merge may place pre-packed and packed documents in one segment. Scan the
        // legacy fields only when the exact point DocValues do not cover every document.
        if (resolution == SpatialPointFieldResolution.LegacyGeo
            || !hasPackedField
            || !reader.HasBinaryDocValuesForEveryDocument(GeoPointDocValues.GetFieldName(query.Field)))
            CollectLegacyGeoBounds(reader, query.Field, bounds, matched, documentIds, hasPackedField);
        CollectGeoMatches(
            reader,
            query.Field,
            bounds,
            documentIds,
            query.Boost,
            useExactGeoDocValues: resolution == SpatialPointFieldResolution.GeoPoint,
            ref collector);
    }

    private static void ExecuteGeoDistanceQuery(GeoDistanceQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!TryCreateGeoDistanceBounds(query, out GeoQueryBounds bounds))
            return;

        SpatialPointFieldResolution resolution = SpatialPointFieldCompatibility.Resolve(reader, query.Field);
        if (resolution is not (SpatialPointFieldResolution.GeoPoint or SpatialPointFieldResolution.LegacyGeo))
            return;

        string latField = query.Field + "_lat";
        string lonField = query.Field + "_lon";
        bool hasPackedField = SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
            reader, query.Field, SpatialFieldKind.GeoPoint, out PackedBkdFieldMetadata metadata);
        var matched = new RoaringBitmap();
        var documentIds = new List<int>();
        bool hasLegacyGeoDocuments = resolution == SpatialPointFieldResolution.LegacyGeo
            || !hasPackedField
            || !reader.HasBinaryDocValuesForEveryDocument(GeoPointDocValues.GetFieldName(query.Field));

        if (hasPackedField)
        {
            bool canRepeat = hasLegacyGeoDocuments || bounds.LongitudeRangeCount > 1 || metadata.PointCount != metadata.DocumentCount;
            CollectPackedGeoBounds(reader, query.Field, bounds, canRepeat ? matched : null, documentIds);
        }

        if (hasLegacyGeoDocuments)
            CollectLegacyGeoBounds(reader, query.Field, bounds, matched, documentIds, hasPackedField);

        int docBase = reader.DocBase;
        float score = query.Boost;
        string exactField = GeoPointDocValues.GetFieldName(query.Field);
        // This pin (nested under the caller's segment query lease when there is one) keeps the
        // column and its mapped input valid for the loop. Another field can use the names of the
        // coordinate fields, so the exact pair is used whenever there is one.
        using var columnPin = reader.AcquireQueryLease();
        reader.TryGetPinnedBinaryDocValuesColumn(exactField, out var exactColumn);
        // The tree gives the documents by place. The points are stored by document, so read them in that order.
        documentIds.Sort();
        foreach (int docId in documentIds)
        {
            if (!reader.IsLive(docId))
                continue;

            double minimumDistance = double.PositiveInfinity;
            if (resolution == SpatialPointFieldResolution.LegacyGeo
                && reader.TryGetNumericValue(latField, docId, out double legacyLatitude)
                && reader.TryGetNumericValue(lonField, docId, out double legacyLongitude))
            {
                minimumDistance = GeoEncodingUtils.HaversineDistance(
                    query.CentreLat, query.CentreLon, legacyLatitude, legacyLongitude);
            }
            else if (resolution == SpatialPointFieldResolution.GeoPoint
                && exactColumn is not null
                && exactColumn.GetValueRange(docId, out int firstValue) is int valueCount and > 0)
            {
                for (int valueIndex = firstValue; valueIndex < firstValue + valueCount; valueIndex++)
                {
                    DecodeGeoPoint(exactColumn, valueIndex, query.Field, out double latitude, out double longitude);
                    double distance = GeoEncodingUtils.HaversineDistance(
                        query.CentreLat, query.CentreLon, latitude, longitude);
                    if (distance < minimumDistance)
                        minimumDistance = distance;
                }
            }
            else if (reader.TryGetNumericValue(latField, docId, out double latitude)
                && reader.TryGetNumericValue(lonField, docId, out double longitude))
            {
                minimumDistance = GeoEncodingUtils.HaversineDistance(
                    query.CentreLat, query.CentreLon, latitude, longitude);
            }

            if (minimumDistance <= query.RadiusMetres)
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }
    }

    private static void ExecuteXYBoundingBoxQuery(XYBoundingBoxQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
                reader, query.Field, SpatialFieldKind.XYPoint, out _))
            return;

        XYRectangle bounds = query.Bounds;
        Span<byte> minimum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> maximum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        XYEncodingUtils.Encode(bounds.MinX, minimum);
        XYEncodingUtils.Encode(bounds.MinY, minimum[PackedBkdConfig.FixedBytesPerDimension..]);
        XYEncodingUtils.Encode(bounds.MaxX, maximum);
        XYEncodingUtils.Encode(bounds.MaxY, maximum[PackedBkdConfig.FixedBytesPerDimension..]);

        var matched = new RoaringBitmap();
        var documentIds = new List<int>();
        var visitor = new PackedBkdBoundsVisitor(minimum, maximum, matched, documentIds);
        if (!reader.IntersectPackedBkd(query.Field, ref visitor))
            return;

        CollectXYMatches(reader, query.Field, documentIds, query.Boost, ref collector);
    }

    private static void ExecuteXYDistanceQuery(XYDistanceQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (!SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
                reader, query.Field, SpatialFieldKind.XYPoint, out _))
            return;

        double rawMinimumX = (double)query.Centre.X - query.Radius;
        double rawMinimumY = (double)query.Centre.Y - query.Radius;
        double rawMaximumX = (double)query.Centre.X + query.Radius;
        double rawMaximumY = (double)query.Centre.Y + query.Radius;
        var bounds = new XYRectangle(
            RoundMinimumCoordinate(rawMinimumX),
            RoundMinimumCoordinate(rawMinimumY),
            RoundMaximumCoordinate(rawMaximumX),
            RoundMaximumCoordinate(rawMaximumY));

        Span<byte> minimum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> maximum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        XYEncodingUtils.Encode(bounds.MinX, minimum);
        XYEncodingUtils.Encode(bounds.MinY, minimum[PackedBkdConfig.FixedBytesPerDimension..]);
        XYEncodingUtils.Encode(bounds.MaxX, maximum);
        XYEncodingUtils.Encode(bounds.MaxY, maximum[PackedBkdConfig.FixedBytesPerDimension..]);

        var matched = new RoaringBitmap();
        var documentIds = new List<int>();
        var visitor = new PackedBkdBoundsVisitor(minimum, maximum, matched, documentIds);
        if (!reader.IntersectPackedBkd(query.Field, ref visitor))
            return;

        double radiusSquared = (double)query.Radius * query.Radius;
        int docBase = reader.DocBase;
        float score = query.Boost;
        foreach (int docId in documentIds)
        {
            if (reader.IsLive(docId)
                && TryFindNearestXYPoint(reader, query.Field, docId, query.Centre, out double nearestSquared)
                && nearestSquared <= radiusSquared)
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, query.Field, score));
        }
    }

    private static void CollectXYMatches(
        SegmentReader reader,
        string field,
        List<int> documentIds,
        float boost,
        ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        foreach (int docId in documentIds)
        {
            if (reader.IsLive(docId))
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, field, boost));
        }
    }

    private static float RoundMinimumCoordinate(double value)
    {
        if (value <= -float.MaxValue)
            return -float.MaxValue;
        if (value >= float.MaxValue)
            return float.MaxValue;

        float rounded = (float)value;
        return rounded > value ? MathF.BitDecrement(rounded) : rounded;
    }

    private static float RoundMaximumCoordinate(double value)
    {
        if (value >= float.MaxValue)
            return float.MaxValue;
        if (value <= -float.MaxValue)
            return -float.MaxValue;

        float rounded = (float)value;
        return rounded < value ? MathF.BitIncrement(rounded) : rounded;
    }

    private static void CollectPackedGeoBounds(
        SegmentReader reader,
        string field,
        GeoQueryBounds bounds,
        RoaringBitmap? matched,
        List<int> documentIds)
    {
        Span<byte> minimum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> maximum = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        for (int rangeIndex = 0; rangeIndex < bounds.LongitudeRangeCount; rangeIndex++)
        {
            GeoLongitudeRange longitude = bounds.GetLongitudeRange(rangeIndex);
            GeoEncodingUtils.WriteLonSortable(longitude.Minimum, minimum);
            GeoEncodingUtils.WriteLatSortable(bounds.MinimumLatitude, minimum[PackedBkdConfig.FixedBytesPerDimension..]);
            GeoEncodingUtils.WriteLonSortable(longitude.Maximum, maximum);
            GeoEncodingUtils.WriteLatSortable(bounds.MaximumLatitude, maximum[PackedBkdConfig.FixedBytesPerDimension..]);

            var visitor = new PackedBkdBoundsVisitor(minimum, maximum, matched, documentIds);
            reader.IntersectPackedBkd(field, ref visitor);
        }
    }

    private static void CollectLegacyGeoBounds(
        SegmentReader reader,
        string field,
        GeoQueryBounds bounds,
        RoaringBitmap matched,
        List<int> documentIds,
        bool packedFieldPresent)
    {
        string latField = field + "_lat";
        string lonField = field + "_lon";
        var latitudeCandidates = reader.GetNumericRange(latField, bounds.MinimumLatitude, bounds.MaximumLatitude);
        if (latitudeCandidates.Count == 0)
            return;

        string exactField = GeoPointDocValues.GetFieldName(field);
        foreach (var (docId, _) in latitudeCandidates)
        {
            if (!reader.IsLive(docId))
                continue;
            if (packedFieldPresent && reader.TryGetBinaryDocValues(exactField, docId, out _))
                continue;
            if (!reader.TryGetNumericValue(lonField, docId, out double longitude)
                || !bounds.ContainsLongitude(longitude)
                || matched.Contains(docId))
                continue;

            matched.Add(docId);
            documentIds.Add(docId);
        }
    }

    private static void CollectGeoMatches(
        SegmentReader reader,
        string field,
        GeoQueryBounds bounds,
        List<int> documentIds,
        float boost,
        bool useExactGeoDocValues,
        ref TopNCollector collector)
    {
        int docBase = reader.DocBase;
        string exactField = GeoPointDocValues.GetFieldName(field);
        // This pin (nested under the caller's segment query lease when there is one) keeps the
        // column and its mapped input valid for the loop.
        using var columnPin = reader.AcquireQueryLease();
        BinaryDocValuesColumn? exactColumn = null;
        if (useExactGeoDocValues)
            reader.TryGetPinnedBinaryDocValuesColumn(exactField, out exactColumn);
        foreach (int docId in documentIds)
        {
            if (!reader.IsLive(docId))
                continue;

            bool matches = false;
            int valueCount = 0;
            int firstValue = 0;
            if (exactColumn is not null)
                valueCount = exactColumn.GetValueRange(docId, out firstValue);
            if (valueCount > 0)
            {
                for (int valueIndex = firstValue; valueIndex < firstValue + valueCount; valueIndex++)
                {
                    DecodeGeoPoint(exactColumn!, valueIndex, field, out double latitude, out double longitude);
                    if (latitude >= bounds.MinimumLatitude && latitude <= bounds.MaximumLatitude
                        && bounds.ContainsLongitude(longitude))
                    {
                        matches = true;
                        break;
                    }
                }
            }
            else
            {
                matches = true;
            }

            if (matches)
                collector.Collect(docBase + docId, ApplyFieldBoost(reader, docId, field, boost));
        }
    }

    /// <summary>Decodes one exact geo point from a pinned binary column through a stack buffer.</summary>
    private static void DecodeGeoPoint(
        BinaryDocValuesColumn column,
        int valueIndex,
        string field,
        out double latitude,
        out double longitude)
    {
        Span<byte> buffer = stackalloc byte[GeoPointDocValues.ValueLength];
        int length = column.CopyValue(valueIndex, buffer);
        if (length != GeoPointDocValues.ValueLength
            || !GeoPointDocValues.TryDecode(buffer, out latitude, out longitude))
            throw new InvalidDataException($"Geo point DocValues for field '{field}' are malformed.");
    }

    private sealed class LiveDocsPostFilterMask : Util.IBitSet
    {
        private readonly SegmentReader _reader;
        private readonly Util.IBitSet? _queryFilter;

        public LiveDocsPostFilterMask(SegmentReader reader, Util.IBitSet? queryFilter)
        {
            _reader = reader;
            _queryFilter = queryFilter;
        }

        public int Cardinality => _queryFilter?.Cardinality ?? _reader.Info.LiveDocCount;

        public bool Contains(int docId)
            => _reader.IsLive(docId) && (_queryFilter?.Contains(docId) ?? true);
    }

    private static bool TryCreateGeoBounds(
        double minimumLatitude,
        double maximumLatitude,
        double minimumLongitude,
        double maximumLongitude,
        out GeoQueryBounds bounds)
    {
        bounds = default;
        if (!double.IsFinite(minimumLatitude) || !double.IsFinite(maximumLatitude)
            || !double.IsFinite(minimumLongitude) || !double.IsFinite(maximumLongitude)
            || minimumLatitude < -90 || maximumLatitude > 90 || minimumLatitude > maximumLatitude
            || minimumLongitude < -180 || minimumLongitude > 180
            || maximumLongitude < -180 || maximumLongitude > 180)
            return false;

        if (minimumLongitude <= maximumLongitude)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(minimumLongitude, maximumLongitude), default, 1);
        }
        else
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(minimumLongitude, 180),
                new GeoLongitudeRange(-180, maximumLongitude), 2);
        }

        return true;
    }

    private static bool TryCreateGeoDistanceBounds(GeoDistanceQuery query, out GeoQueryBounds bounds)
    {
        bounds = default;
        if (!double.IsFinite(query.RadiusMetres) && !double.IsPositiveInfinity(query.RadiusMetres)
            || query.RadiusMetres < 0 || double.IsNaN(query.CentreLat) || double.IsNaN(query.CentreLon)
            || double.IsInfinity(query.CentreLat) || double.IsInfinity(query.CentreLon))
            return false;

        bool centreIsValid = query.CentreLat is >= -90 and <= 90 && query.CentreLon is >= -180 and <= 180;
        var (latitudeDelta, longitudeDelta) = centreIsValid ? GeoCircleBounds.Reach(query.CentreLat, query.RadiusMetres) : (180, 180);
        double minimumLatitude = Math.Max(-90, query.CentreLat - latitudeDelta);
        double maximumLatitude = Math.Min(90, query.CentreLat + latitudeDelta);
        if (longitudeDelta >= 180)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(-180, 180), default, 1);
            return true;
        }

        double west = query.CentreLon - longitudeDelta;
        double east = query.CentreLon + longitudeDelta;
        if (west < -180)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(-180, east),
                new GeoLongitudeRange(west + 360, 180), 2);
        }
        else if (east > 180)
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(west, 180),
                new GeoLongitudeRange(-180, east - 360), 2);
        }
        else
        {
            bounds = new GeoQueryBounds(minimumLatitude, maximumLatitude,
                new GeoLongitudeRange(west, east), default, 1);
        }

        return true;
    }

    private readonly record struct GeoLongitudeRange(double Minimum, double Maximum);

    private readonly record struct GeoQueryBounds(
        double MinimumLatitude,
        double MaximumLatitude,
        GeoLongitudeRange FirstLongitudeRange,
        GeoLongitudeRange SecondLongitudeRange,
        int LongitudeRangeCount)
    {
        internal GeoLongitudeRange GetLongitudeRange(int index)
            => index switch
            {
                0 => FirstLongitudeRange,
                1 when LongitudeRangeCount > 1 => SecondLongitudeRange,
                _ => throw new ArgumentOutOfRangeException(nameof(index))
            };

        internal bool ContainsLongitude(double longitude)
        {
            for (int i = 0; i < LongitudeRangeCount; i++)
            {
                GeoLongitudeRange range = GetLongitudeRange(i);
                if (longitude >= range.Minimum && longitude <= range.Maximum)
                    return true;
            }

            return false;
        }
    }
}

namespace Rowles.LeanCorpus.Search.Spatial.Internal;

/// <summary>Prepares built-in Geo and XY geometries as deterministic Packed BKD values.</summary>
internal static partial class ShapeTessellator
{
    private const int MaximumInputVertices = 100_000;
    private const int MaximumGeometryComponents = 100_000;
    private const int MaximumOutputPrimitives = 1_000_000;

    internal static void ValidateGeoFieldGeometry(IGeoGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        CheckGeometryComplexity(geometry);
        switch (geometry)
        {
            case GeoPoint or GeoRectangle or GeoLineString or GeoPolygon:
                return;
            case GeoGeometryCollection collection:
                foreach (IGeoGeometry component in collection.Geometries)
                    if (component is GeoCircle || component is not (GeoPoint or GeoRectangle or GeoLineString or GeoPolygon))
                        throw new ArgumentException("Shape fields accept only built-in non-circle geographic geometries.", nameof(geometry));
                return;
            default:
                throw new ArgumentException("Shape fields accept only built-in non-circle geographic geometries.", nameof(geometry));
        }
    }

    internal static void ValidateXYFieldGeometry(IXYGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        CheckGeometryComplexity(geometry);
        switch (geometry)
        {
            case XYPoint or XYRectangle or XYLineString or XYPolygon:
                return;
            case XYGeometryCollection collection:
                foreach (IXYGeometry component in collection.Geometries)
                    if (component is XYCircle || component is not (XYPoint or XYRectangle or XYLineString or XYPolygon))
                        throw new ArgumentException("Shape fields accept only built-in non-circle Cartesian geometries.", nameof(geometry));
                return;
            default:
                throw new ArgumentException("Shape fields accept only built-in non-circle Cartesian geometries.", nameof(geometry));
        }
    }

    internal static void ValidateGeoQueryGeometry(IGeoGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        CheckGeometryComplexity(geometry);
        switch (geometry)
        {
            case GeoPoint or GeoRectangle or GeoCircle or GeoLineString or GeoPolygon:
                return;
            case GeoGeometryCollection collection:
                foreach (IGeoGeometry component in collection.Geometries)
                    if (component is not (GeoPoint or GeoRectangle or GeoCircle or GeoLineString or GeoPolygon))
                        throw new ArgumentException("Shape queries accept only built-in geographic geometries.", nameof(geometry));
                return;
            default:
                throw new ArgumentException("Shape queries accept only built-in geographic geometries.", nameof(geometry));
        }
    }

    internal static void ValidateXYQueryGeometry(IXYGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        CheckGeometryComplexity(geometry);
        switch (geometry)
        {
            case XYPoint or XYRectangle or XYCircle or XYLineString or XYPolygon:
                return;
            case XYGeometryCollection collection:
                foreach (IXYGeometry component in collection.Geometries)
                    if (component is not (XYPoint or XYRectangle or XYCircle or XYLineString or XYPolygon))
                        throw new ArgumentException("Shape queries accept only built-in Cartesian geometries.", nameof(geometry));
                return;
            default:
                throw new ArgumentException("Shape queries accept only built-in Cartesian geometries.", nameof(geometry));
        }
    }

    internal static List<ShapePrimitive> PrepareGeo(IGeoGeometry geometry, uint valueOrdinal)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var values = new List<ShapePrimitive>();
        TessellateGeo(geometry, valueOrdinal, new ShapePrimitiveListSink(values));
        return values;
    }

    internal static void TessellateGeo(IGeoGeometry geometry, uint valueOrdinal, IShapePrimitiveSink output)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(output);
        CheckGeometryComplexity(geometry);
        switch (geometry)
        {
            case GeoPoint point:
                AddPoint(output, SpatialFieldKind.GeoShape, point.Longitude, point.Latitude, valueOrdinal);
                break;
            case GeoRectangle rectangle:
                AppendGeoRectangle(output, rectangle, valueOrdinal);
                break;
            case GeoLineString line:
                AppendGeoLine(output, line.Points, valueOrdinal);
                break;
            case GeoPolygon polygon:
                AppendGeoPolygon(output, polygon.Shell, polygon.Holes, valueOrdinal);
                break;
            case GeoGeometryCollection collection:
                foreach (IGeoGeometry component in collection.Geometries)
                    AppendGeoComponent(output, component, valueOrdinal);
                break;
            case GeoCircle:
                throw new ArgumentException("Circles are query-only and cannot be indexed as shape fields.", nameof(geometry));
            default:
                throw new ArgumentException("Shape fields accept only built-in geographic geometries.", nameof(geometry));
        }

        CheckOutputCount(output.Count);
    }

    internal static List<ShapePrimitive> PrepareXY(IXYGeometry geometry, uint valueOrdinal)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var values = new List<ShapePrimitive>();
        TessellateXY(geometry, valueOrdinal, new ShapePrimitiveListSink(values));
        return values;
    }

    internal static void TessellateXY(IXYGeometry geometry, uint valueOrdinal, IShapePrimitiveSink output)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(output);
        CheckGeometryComplexity(geometry);
        switch (geometry)
        {
            case XYPoint point:
                AddPoint(output, SpatialFieldKind.XYShape, point.X, point.Y, valueOrdinal);
                break;
            case XYRectangle rectangle:
                AppendXYRectangle(output, rectangle, valueOrdinal);
                break;
            case XYLineString line:
                AppendXYLine(output, line.Points, valueOrdinal);
                break;
            case XYPolygon polygon:
                AppendXYPolygon(output, polygon.Shell, polygon.Holes, valueOrdinal);
                break;
            case XYGeometryCollection collection:
                foreach (IXYGeometry component in collection.Geometries)
                    AppendXYComponent(output, component, valueOrdinal);
                break;
            case XYCircle:
                throw new ArgumentException("Circles are query-only and cannot be indexed as shape fields.", nameof(geometry));
            default:
                throw new ArgumentException("Shape fields accept only built-in Cartesian geometries.", nameof(geometry));
        }

        CheckOutputCount(output.Count);
    }

    private static void AppendGeoComponent(IShapePrimitiveSink output, IGeoGeometry geometry, uint ordinal)
    {
        switch (geometry)
        {
            case GeoPoint point:
                AddPoint(output, SpatialFieldKind.GeoShape, point.Longitude, point.Latitude, ordinal);
                break;
            case GeoRectangle rectangle:
                AppendGeoRectangle(output, rectangle, ordinal);
                break;
            case GeoLineString line:
                AppendGeoLine(output, line.Points, ordinal);
                break;
            case GeoPolygon polygon:
                AppendGeoPolygon(output, polygon.Shell, polygon.Holes, ordinal);
                break;
            case GeoCircle:
                throw new ArgumentException("Circles are query-only and cannot be indexed as shape fields.", nameof(geometry));
            default:
                throw new ArgumentException("Shape fields accept only built-in geographic geometries.", nameof(geometry));
        }
    }

    private static void AppendXYComponent(IShapePrimitiveSink output, IXYGeometry geometry, uint ordinal)
    {
        switch (geometry)
        {
            case XYPoint point:
                AddPoint(output, SpatialFieldKind.XYShape, point.X, point.Y, ordinal);
                break;
            case XYRectangle rectangle:
                AppendXYRectangle(output, rectangle, ordinal);
                break;
            case XYLineString line:
                AppendXYLine(output, line.Points, ordinal);
                break;
            case XYPolygon polygon:
                AppendXYPolygon(output, polygon.Shell, polygon.Holes, ordinal);
                break;
            case XYCircle:
                throw new ArgumentException("Circles are query-only and cannot be indexed as shape fields.", nameof(geometry));
            default:
                throw new ArgumentException("Shape fields accept only built-in Cartesian geometries.", nameof(geometry));
        }
    }

    private static void AppendGeoRectangle(IShapePrimitiveSink output, GeoRectangle rectangle, uint ordinal)
    {
        double west = QuantiseGeoLongitude(rectangle.West);
        double east = QuantiseGeoLongitude(rectangle.East) + (rectangle.CrossesDateline ? 360 : 0);
        double south = QuantiseGeoLatitude(rectangle.South);
        double north = QuantiseGeoLatitude(rectangle.North);
        if (south == north && west == east)
        {
            AddPoint(output, SpatialFieldKind.GeoShape, west, south, ordinal);
            return;
        }
        if (south == north)
        {
            AppendGeoLineCoordinates(output, [new WorkVertex(west, south, true), new WorkVertex(east, south, true)], ordinal);
            return;
        }
        if (west == east)
        {
            AppendGeoLineCoordinates(output, [new WorkVertex(west, south, true), new WorkVertex(west, north, true)], ordinal);
            return;
        }

        var shell = new List<WorkVertex>
        {
            new(west, south, true),
            new(east, south, true),
            new(east, north, true),
            new(west, north, true),
        };
        AppendGeoPolygonWork(output, shell, [], ordinal);
    }

    private static void AppendXYRectangle(IShapePrimitiveSink output, XYRectangle rectangle, uint ordinal)
    {
        double minX = CanonicalXY(rectangle.MinX);
        double minY = CanonicalXY(rectangle.MinY);
        double maxX = CanonicalXY(rectangle.MaxX);
        double maxY = CanonicalXY(rectangle.MaxY);
        if (minX == maxX && minY == maxY)
        {
            AddPoint(output, SpatialFieldKind.XYShape, minX, minY, ordinal);
            return;
        }
        if (minY == maxY)
        {
            AddLine(output, SpatialFieldKind.XYShape, new WorkVertex(minX, minY, true), new WorkVertex(maxX, maxY, true), ordinal);
            return;
        }
        if (minX == maxX)
        {
            AddLine(output, SpatialFieldKind.XYShape, new WorkVertex(minX, minY, true), new WorkVertex(maxX, maxY, true), ordinal);
            return;
        }

        var shell = new List<WorkVertex>
        {
            new(minX, minY, true),
            new(maxX, minY, true),
            new(maxX, maxY, true),
            new(minX, maxY, true),
        };
        AppendXYPolygonWork(output, shell, [], ordinal);
    }

    private static void AppendGeoLine(IShapePrimitiveSink output, IReadOnlyList<GeoPoint> points, uint ordinal)
    {
        var unwrapped = CreateGeoRing(points, referenceLongitude: null, requireClosed: false);
        AppendGeoLineCoordinates(output, unwrapped, ordinal);
    }

    private static void AppendGeoLineCoordinates(IShapePrimitiveSink output, IReadOnlyList<WorkVertex> points, uint ordinal)
    {
        for (int i = 0; i + 1 < points.Count; i++)
            SplitGeoLineSegment(output, points[i], points[i + 1], ordinal);
    }

    private static void SplitGeoLineSegment(IShapePrimitiveSink output, WorkVertex first, WorkVertex second, uint ordinal)
    {
        if (first.X == second.X && first.Y == second.Y)
        {
            AddPoint(output, SpatialFieldKind.GeoShape, first.X, first.Y, ordinal);
            return;
        }

        int firstStrip = StripIndex(first.X);
        int secondStrip = StripIndex(second.X);
        if (firstStrip == secondStrip)
        {
            AddLine(output, SpatialFieldKind.GeoShape,
                new WorkVertex(ShiftLongitude(first.X, firstStrip), first.Y, true),
                new WorkVertex(ShiftLongitude(second.X, firstStrip), second.Y, true), ordinal);
            return;
        }

        int stripStep = secondStrip > firstStrip ? 1 : -1;
        double seam = stripStep > 0 ? 180d + 360d * firstStrip : -180d + 360d * firstStrip;
        double fraction = (seam - first.X) / (second.X - first.X);
        double seamY = first.Y + (second.Y - first.Y) * fraction;
        if (first.X != seam || first.Y != seamY)
            AddLine(output, SpatialFieldKind.GeoShape,
                new WorkVertex(ShiftLongitude(first.X, firstStrip), first.Y, true),
                new WorkVertex(ShiftLongitude(seam, firstStrip), seamY, true), ordinal);
        if (second.X != seam || second.Y != seamY)
            AddLine(output, SpatialFieldKind.GeoShape,
                new WorkVertex(ShiftLongitude(seam, secondStrip), seamY, true),
                new WorkVertex(ShiftLongitude(second.X, secondStrip), second.Y, true), ordinal);
    }

    private static void AppendXYLine(IShapePrimitiveSink output, IReadOnlyList<XYPoint> points, uint ordinal)
    {
        CheckVertexCount(points.Count);
        for (int i = 0; i + 1 < points.Count; i++)
        {
            var first = new WorkVertex(CanonicalXY(points[i].X), CanonicalXY(points[i].Y), true);
            var second = new WorkVertex(CanonicalXY(points[i + 1].X), CanonicalXY(points[i + 1].Y), true);
            AddLine(output, SpatialFieldKind.XYShape, first, second, ordinal);
        }
    }

    private static void AppendGeoPolygon(
        IShapePrimitiveSink output,
        IReadOnlyList<GeoPoint> shellPoints,
        IReadOnlyList<IReadOnlyList<GeoPoint>> holes,
        uint ordinal)
    {
        List<WorkVertex> shell = CreateGeoRing(shellPoints, referenceLongitude: null, requireClosed: true);
        var workHoles = new List<List<WorkVertex>>(holes.Count);
        foreach (IReadOnlyList<GeoPoint> hole in holes)
            workHoles.Add(CreateGeoRing(hole, shell[0].X, requireClosed: true));
        AppendGeoPolygonWork(output, shell, workHoles, ordinal);
    }

    private static void AppendXYPolygon(
        IShapePrimitiveSink output,
        IReadOnlyList<XYPoint> shellPoints,
        IReadOnlyList<IReadOnlyList<XYPoint>> holes,
        uint ordinal)
    {
        List<WorkVertex> shell = CreateXYRing(shellPoints);
        var workHoles = new List<List<WorkVertex>>(holes.Count);
        foreach (IReadOnlyList<XYPoint> hole in holes)
            workHoles.Add(CreateXYRing(hole));
        AppendXYPolygonWork(output, shell, workHoles, ordinal);
    }

    private static void AppendGeoPolygonWork(
        IShapePrimitiveSink output,
        List<WorkVertex> shell,
        List<List<WorkVertex>> holes,
        uint ordinal)
    {
        List<WorkTriangle> triangles = Triangulate(shell, holes);
        foreach (WorkTriangle triangle in triangles)
            SplitGeoTriangle(output, triangle, ordinal);
    }

    private static void AppendXYPolygonWork(
        IShapePrimitiveSink output,
        List<WorkVertex> shell,
        List<List<WorkVertex>> holes,
        uint ordinal)
    {
        List<WorkTriangle> triangles = Triangulate(shell, holes);
        foreach (WorkTriangle triangle in triangles)
        {
            ShapeVertex a = ShapePrimitiveCodec.Quantise(new ShapeVertex(triangle.A.X, triangle.A.Y), SpatialFieldKind.XYShape);
            ShapeVertex b = ShapePrimitiveCodec.Quantise(new ShapeVertex(triangle.B.X, triangle.B.Y), SpatialFieldKind.XYShape);
            ShapeVertex c = ShapePrimitiveCodec.Quantise(new ShapeVertex(triangle.C.X, triangle.C.Y), SpatialFieldKind.XYShape);
            if (SignedArea(a.X, a.Y, b.X, b.Y, c.X, c.Y) <= 0)
                continue;
            AddTriangle(output, a, triangle.EdgeAB, b, triangle.EdgeBC, c, triangle.EdgeCA, ordinal);
        }
    }

    private static void SplitGeoTriangle(IShapePrimitiveSink output, WorkTriangle triangle, uint ordinal)
    {
        double minimumX = Math.Min(triangle.A.X, Math.Min(triangle.B.X, triangle.C.X));
        double maximumX = Math.Max(triangle.A.X, Math.Max(triangle.B.X, triangle.C.X));
        int firstStrip = StripIndex(minimumX);
        int lastStrip = StripIndex(maximumX);
        if (lastStrip - firstStrip > 1)
            throw new ArgumentException("A geographic shape primitive cannot span more than one Date Line seam.");

        for (int strip = firstStrip; strip <= lastStrip; strip++)
        {
            var clipped = new List<ClipVertex>(5)
            {
                new(triangle.A with { SourceToNext = triangle.EdgeAB }, triangle.EdgeCA),
                new(triangle.B with { SourceToNext = triangle.EdgeBC }, triangle.EdgeAB),
                new(triangle.C with { SourceToNext = triangle.EdgeCA }, triangle.EdgeBC),
            };
            clipped = ClipToLongitude(clipped, -180d + 360d * strip, keepGreater: true);
            if (clipped.Count < 3)
                continue;
            clipped = ClipToLongitude(clipped, 180d + 360d * strip, keepGreater: false);
            if (clipped.Count < 3)
                continue;

            var vertices = new List<WorkVertex>(clipped.Count);
            for (int i = 0; i < clipped.Count; i++)
            {
                ClipVertex current = clipped[i];
                ClipVertex next = clipped[(i + 1) % clipped.Count];
                double shiftedLongitude = ShiftLongitude(current.Vertex.X, strip);
                if (vertices.Count == 0 || !SamePosition(vertices[^1], shiftedLongitude, current.Vertex.Y))
                    vertices.Add(new WorkVertex(shiftedLongitude, current.Vertex.Y, next.IncomingSource));
                else
                    vertices[^1] = vertices[^1] with { SourceToNext = next.IncomingSource };
            }
            if (vertices.Count > 1 && SamePosition(vertices[0], vertices[^1].X, vertices[^1].Y))
                vertices.RemoveAt(vertices.Count - 1);
            if (vertices.Count < 3)
                continue;

            for (int i = 1; i + 1 < vertices.Count; i++)
            {
                WorkVertex a = vertices[0];
                WorkVertex b = vertices[i];
                WorkVertex c = vertices[i + 1];
                ShapeVertex encodedA = ShapePrimitiveCodec.Quantise(new ShapeVertex(a.X, a.Y), SpatialFieldKind.GeoShape);
                ShapeVertex encodedB = ShapePrimitiveCodec.Quantise(new ShapeVertex(b.X, b.Y), SpatialFieldKind.GeoShape);
                ShapeVertex encodedC = ShapePrimitiveCodec.Quantise(new ShapeVertex(c.X, c.Y), SpatialFieldKind.GeoShape);
                if (SignedArea(encodedA.X, encodedA.Y, encodedB.X, encodedB.Y, encodedC.X, encodedC.Y) <= 0)
                    continue;

                bool edgeAB = i == 1 && a.SourceToNext;
                bool edgeBC = b.SourceToNext;
                bool edgeCA = i + 1 == vertices.Count - 1 && c.SourceToNext;
                AddTriangle(output, encodedA, edgeAB, encodedB, edgeBC, encodedC, edgeCA, ordinal);
            }
        }
    }

    private static List<ClipVertex> ClipToLongitude(List<ClipVertex> input, double boundary, bool keepGreater)
    {
        if (input.Count == 0)
            return input;
        var output = new List<ClipVertex>(input.Count + 2);
        for (int i = 0; i < input.Count; i++)
        {
            ClipVertex start = input[i];
            ClipVertex end = input[(i + 1) % input.Count];
            bool startInside = keepGreater ? start.Vertex.X >= boundary : start.Vertex.X <= boundary;
            bool endInside = keepGreater ? end.Vertex.X >= boundary : end.Vertex.X <= boundary;
            if (startInside && endInside)
            {
                AppendClipVertex(output, end with { IncomingSource = start.Vertex.SourceToNext });
            }
            else if (startInside)
            {
                AppendClipVertex(output, IntersectLongitude(start.Vertex, end.Vertex, boundary, start.Vertex.SourceToNext));
            }
            else if (endInside)
            {
                AppendClipVertex(output, IntersectLongitude(start.Vertex, end.Vertex, boundary, incomingSource: false));
                AppendClipVertex(output, end with { IncomingSource = start.Vertex.SourceToNext });
            }
        }

        if (output.Count > 1 && SamePosition(output[0].Vertex, output[^1].Vertex.X, output[^1].Vertex.Y))
        {
            output[0] = output[0] with { IncomingSource = output[^1].IncomingSource };
            output.RemoveAt(output.Count - 1);
        }

        // The next clip and the triangles read whether a side is part of the outline from the vertex it starts at.
        for (int i = 0; i < output.Count; i++)
            output[i] = output[i] with
            {
                Vertex = output[i].Vertex with { SourceToNext = output[(i + 1) % output.Count].IncomingSource },
            };
        return output;
    }

    private static ClipVertex IntersectLongitude(WorkVertex start, WorkVertex end, double longitude, bool incomingSource)
    {
        double fraction = (longitude - start.X) / (end.X - start.X);
        double latitude = start.Y + (end.Y - start.Y) * fraction;
        return new ClipVertex(new WorkVertex(longitude, latitude, false), incomingSource);
    }

    private static void AppendClipVertex(List<ClipVertex> output, ClipVertex vertex)
    {
        // The side between two copies of a place has no length, so only the side that reaches the first copy counts.
        if (output.Count == 0 || !SamePosition(output[^1].Vertex, vertex.Vertex.X, vertex.Vertex.Y))
            output.Add(vertex);
    }

    private static bool OnSegment(WorkVertex a, WorkVertex b, WorkVertex point)
        => OnSegment(a.X, a.Y, b.X, b.Y, point.X, point.Y);

    private static bool OnSegment(WorkVertex a, WorkVertex b, double x, double y)
        => OnSegment(a.X, a.Y, b.X, b.Y, x, y);

    private static bool OnSegment(double ax, double ay, double bx, double by, double x, double y)
        => SignedArea(ax, ay, bx, by, x, y).Equals(0d)
            && x >= Math.Min(ax, bx) && x <= Math.Max(ax, bx)
            && y >= Math.Min(ay, by) && y <= Math.Max(ay, by);

    private static double Area(IReadOnlyList<WorkVertex> ring)
    {
        double area = 0;
        for (int i = 0; i < ring.Count; i++)
        {
            WorkVertex a = ring[i];
            WorkVertex b = ring[(i + 1) % ring.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        return area / 2;
    }

    private static List<WorkVertex> CreateGeoRing(
        IReadOnlyList<GeoPoint> points,
        double? referenceLongitude,
        bool requireClosed)
    {
        CheckVertexCount(points.Count);
        int count = points.Count;
        if (requireClosed && count > 1 && points[0].Equals(points[^1]))
            count--;
        var result = new List<WorkVertex>(count);
        double previousLongitude = referenceLongitude ?? 0;
        for (int i = 0; i < count; i++)
        {
            double latitude = QuantiseGeoLatitude(points[i].Latitude);
            double longitude = QuantiseGeoLongitude(points[i].Longitude);
            longitude = i == 0 && referenceLongitude.HasValue
                ? UnwrapNear(referenceLongitude.Value, longitude)
                : result.Count == 0 ? longitude : UnwrapNear(previousLongitude, longitude);
            previousLongitude = longitude;
            if (result.Count == 0 || !SamePosition(result[^1], longitude, latitude))
                result.Add(new WorkVertex(longitude, latitude, true));
        }

        if (requireClosed && result.Count > 1 && SamePosition(result[0], result[^1].X, result[^1].Y))
            result.RemoveAt(result.Count - 1);
        return result;
    }

    private static List<WorkVertex> CreateXYRing(IReadOnlyList<XYPoint> points)
    {
        CheckVertexCount(points.Count);
        int count = points.Count;
        if (count > 1 && points[0].Equals(points[^1]))
            count--;
        var result = new List<WorkVertex>(count);
        for (int i = 0; i < count; i++)
        {
            double x = CanonicalXY(points[i].X);
            double y = CanonicalXY(points[i].Y);
            if (result.Count == 0 || !SamePosition(result[^1], x, y))
                result.Add(new WorkVertex(x, y, true));
        }
        if (result.Count > 1 && SamePosition(result[0], result[^1].X, result[^1].Y))
            result.RemoveAt(result.Count - 1);
        return result;
    }

    private static void AddPoint(IShapePrimitiveSink output, SpatialFieldKind kind, double x, double y, uint ordinal)
    {
        ShapeVertex point = ShapePrimitiveCodec.Quantise(new ShapeVertex(x, y), kind);
        output.Add(new ShapePrimitive(point, point, point, true, true, true, ordinal, ShapePrimitiveKind.Point));
        CheckOutputCount(output.Count);
    }

    private static void AddLine(IShapePrimitiveSink output, SpatialFieldKind kind, WorkVertex first, WorkVertex second, uint ordinal)
    {
        ShapeVertex a = ShapePrimitiveCodec.Quantise(new ShapeVertex(first.X, first.Y), kind);
        ShapeVertex b = ShapePrimitiveCodec.Quantise(new ShapeVertex(second.X, second.Y), kind);
        if (a.XKey == b.XKey && a.YKey == b.YKey)
        {
            output.Add(new ShapePrimitive(a, a, a, true, true, true, ordinal, ShapePrimitiveKind.Point));
        }
        else
        {
            output.Add(new ShapePrimitive(a, b, a, true, true, true, ordinal, ShapePrimitiveKind.Line));
        }
        CheckOutputCount(output.Count);
    }

    private static void AddTriangle(
        IShapePrimitiveSink output,
        ShapeVertex a,
        bool edgeAB,
        ShapeVertex b,
        bool edgeBC,
        ShapeVertex c,
        bool edgeCA,
        uint ordinal)
    {
        output.Add(new ShapePrimitive(a, b, c, edgeAB, edgeBC, edgeCA, ordinal, ShapePrimitiveKind.Triangle));
        CheckOutputCount(output.Count);
    }

    private static void CheckVertexCount(int count)
    {
        if (count > MaximumInputVertices)
            throw new ArgumentException($"A shape component cannot contain more than {MaximumInputVertices} vertices.");
    }

    private static void CheckGeometryComplexity(IGeoGeometry geometry)
    {
        if (geometry is not GeoGeometryCollection collection)
        {
            CheckVertexCount(GeoVertexCount(geometry));
            return;
        }

        if (collection.Geometries.Count > MaximumGeometryComponents)
            throw new ArgumentException($"A shape geometry collection cannot contain more than {MaximumGeometryComponents} components.", nameof(geometry));
        long totalVertices = collection.Geometries.Count;
        foreach (IGeoGeometry component in collection.Geometries)
        {
            if (component is GeoGeometryCollection)
                throw new ArgumentException("Nested shape geometry collections are not supported.", nameof(geometry));
            totalVertices = checked(totalVertices + GeoVertexCount(component));
            if (totalVertices > MaximumInputVertices)
                throw new ArgumentException($"A shape value cannot contain more than {MaximumInputVertices} input vertices and components.", nameof(geometry));
        }
    }

    private static void CheckGeometryComplexity(IXYGeometry geometry)
    {
        if (geometry is not XYGeometryCollection collection)
        {
            CheckVertexCount(XYVertexCount(geometry));
            return;
        }

        if (collection.Geometries.Count > MaximumGeometryComponents)
            throw new ArgumentException($"A shape geometry collection cannot contain more than {MaximumGeometryComponents} components.", nameof(geometry));
        long totalVertices = collection.Geometries.Count;
        foreach (IXYGeometry component in collection.Geometries)
        {
            if (component is XYGeometryCollection)
                throw new ArgumentException("Nested shape geometry collections are not supported.", nameof(geometry));
            totalVertices = checked(totalVertices + XYVertexCount(component));
            if (totalVertices > MaximumInputVertices)
                throw new ArgumentException($"A shape value cannot contain more than {MaximumInputVertices} input vertices and components.", nameof(geometry));
        }
    }

    private static int GeoVertexCount(IGeoGeometry geometry)
        => geometry switch
        {
            GeoPoint => 1,
            GeoRectangle => 4,
            GeoLineString line => line.Points.Count,
            GeoPolygon polygon => checked(polygon.Shell.Count + polygon.Holes.Sum(static hole => hole.Count)),
            GeoCircle => 1,
            _ => throw new ArgumentException("Only built-in Geo geometries are supported.", nameof(geometry)),
        };

    private static int XYVertexCount(IXYGeometry geometry)
        => geometry switch
        {
            XYPoint => 1,
            XYRectangle => 4,
            XYLineString line => line.Points.Count,
            XYPolygon polygon => checked(polygon.Shell.Count + polygon.Holes.Sum(static hole => hole.Count)),
            XYCircle => 1,
            _ => throw new ArgumentException("Only built-in XY geometries are supported.", nameof(geometry)),
        };

    private static void CheckOutputCount(int count)
    {
        if (count > MaximumOutputPrimitives)
            throw new ArgumentException($"A shape value cannot emit more than {MaximumOutputPrimitives} primitives.");
    }

    private static double QuantiseGeoLongitude(double longitude)
        => GeoEncodingUtils.DecodeLon(GeoEncodingUtils.EncodeLon(longitude));

    private static double QuantiseGeoLatitude(double latitude)
        => GeoEncodingUtils.DecodeLat(GeoEncodingUtils.EncodeLat(latitude));

    private static double CanonicalXY(float value) => value == 0f ? 0d : value;

    private static bool SamePosition(WorkVertex vertex, double x, double y)
        => vertex.X == x && vertex.Y == y;

    private static double UnwrapNear(double reference, double longitude)
    {
        while (longitude - reference > 180)
            longitude -= 360;
        while (longitude - reference < -180)
            longitude += 360;
        return longitude;
    }

    /// <summary>Moves a longitude from one turn around the globe to the first, onto the exact coordinate it had before.</summary>
    private static double ShiftLongitude(double longitude, int strip)
    {
        if (strip == 0)
            return longitude;
        double shifted = longitude - (360d * strip);
        // Adding and taking away whole turns rounds, which can end just below a coordinate of the index. Encoding rounds
        // down, so it would then lose a whole step.
        double nearest = QuantiseGeoLongitude(Math.Min(180, shifted + 1e-11));
        return nearest > shifted ? nearest : shifted;
    }

    private static int StripIndex(double longitude)
        => checked((int)Math.Floor((longitude + 180d) / 360d));

    private static double SignedArea(double ax, double ay, double bx, double by, double cx, double cy)
        => (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);

    private readonly record struct WorkVertex(double X, double Y, bool SourceToNext);

    private readonly record struct WorkTriangle(
        WorkVertex A,
        WorkVertex B,
        WorkVertex C,
        bool EdgeAB,
        bool EdgeBC,
        bool EdgeCA);

    private readonly record struct ClipVertex(WorkVertex Vertex, bool IncomingSource);
}

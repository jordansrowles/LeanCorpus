namespace Rowles.LeanCorpus.Search.Spatial.Internal;

/// <summary>
/// Exact predicates over quantised point, line and triangle primitives. Geographic primitives all lie between -180 and 180
/// degrees of longitude, so two of them can meet at a whole turn apart only on the Date Line.
/// </summary>
internal static partial class SpatialGeometryRelations
{
    // How exactly the edge of a circle is found, as a part of the line that crosses it.
    private const double CoverageTolerance = 1e-10;

    // For intervals that already allow for the rounding of their own ends.
    private const double ParameterRounding = 1e-15;

    // The rounding of a few steps in a row, as a part of the numbers in them.
    private const double RoundingError = 64 * 2.220446049250313e-16;

    internal static bool ContainsPoint(ShapePrimitive primitive, ShapeVertex point)
    {
        if (ContainsPointUnwrapped(primitive, point))
            return true;
        return IsGeo(primitive.A)
            && Math.Abs(point.X) >= 180
            && ContainsPointUnwrapped(primitive, Shift(point, -2 * point.X));
    }

    private static bool ContainsPointUnwrapped(ShapePrimitive primitive, ShapeVertex point)
    {
        if (primitive.Kind == ShapePrimitiveKind.Point)
            return Same(primitive.A, point);
        if (primitive.Kind == ShapePrimitiveKind.Line)
            return OnSegment(primitive.A, primitive.B, point);
        return PointInTriangle(point.X, point.Y, primitive.A, primitive.B, primitive.C);
    }

    internal static bool ContainsPoint(IReadOnlyList<ShapePrimitive> primitives, ShapeVertex point)
    {
        foreach (ShapePrimitive primitive in primitives)
            if (ContainsPoint(primitive, point))
                return true;
        return false;
    }

    internal static bool ContainsPoint(GeoCircle circle, ShapeVertex point)
        => GeoEncodingUtils.HaversineDistance(circle.Latitude, circle.Longitude, point.Y, point.X) <= circle.RadiusMetres;

    internal static bool ContainsPoint(XYCircle circle, ShapeVertex point)
    {
        double dx = point.X - circle.X;
        double dy = point.Y - circle.Y;
        return dx * dx + dy * dy <= (double)circle.Radius * circle.Radius;
    }

    internal static bool Intersects(ShapePrimitive first, ShapePrimitive second, bool isGeo)
    {
        if (isGeo)
        {
            for (int turn = -1; turn <= 1; turn++)
                if (IntersectsUnwrapped(first, Shift(second, turn * 360d)))
                    return true;
            return false;
        }
        return IntersectsUnwrapped(first, second);
    }

    private static bool IntersectsUnwrapped(ShapePrimitive first, ShapePrimitive second)
    {
        if (first.Kind == ShapePrimitiveKind.Point)
            return ContainsPointUnwrapped(second, first.A);
        if (second.Kind == ShapePrimitiveKind.Point)
            return ContainsPointUnwrapped(first, second.A);

        int firstEdges = EdgeCount(first);
        int secondEdges = EdgeCount(second);
        for (int i = 0; i < firstEdges; i++)
        {
            GetEdge(first, i, out ShapeVertex a, out ShapeVertex b);
            for (int j = 0; j < secondEdges; j++)
            {
                GetEdge(second, j, out ShapeVertex c, out ShapeVertex d);
                if (SegmentsIntersect(a, b, c, d))
                    return true;
            }
        }

        if (first.Kind == ShapePrimitiveKind.Triangle && ContainsPointUnwrapped(second, first.A))
            return true;
        if (second.Kind == ShapePrimitiveKind.Triangle && ContainsPointUnwrapped(first, second.A))
            return true;
        if (first.Kind == ShapePrimitiveKind.Line && second.Kind == ShapePrimitiveKind.Triangle)
            return ContainsPointUnwrapped(second, first.A) || ContainsPointUnwrapped(second, first.B);
        if (second.Kind == ShapePrimitiveKind.Line && first.Kind == ShapePrimitiveKind.Triangle)
            return ContainsPointUnwrapped(first, second.A) || ContainsPointUnwrapped(first, second.B);
        return false;
    }

    internal static bool LineCoveredByQuery(ShapeVertex a, ShapeVertex b, PreparedShapeQuery query)
    {
        var intervals = new List<ParameterInterval>();
        foreach (ShapePrimitive primitive in query.Primitives)
            AddCoverageIntervals(a, b, primitive, query.IsGeo, intervals);
        foreach (XYCircle circle in query.XYCircles)
            AddCircleInterval(a, b, circle, intervals);
        foreach (GeoCircle circle in query.GeoCircles)
            AddGeoCircleCoverageIntervals(a, b, circle, intervals);
        return IntervalsCoverUnit(intervals);
    }

    internal static bool LineCoveredByPrimitives(
        ShapeVertex a,
        ShapeVertex b,
        IReadOnlyList<ShapePrimitive> primitives,
        bool isGeo)
    {
        var intervals = new List<ParameterInterval>();
        foreach (ShapePrimitive primitive in primitives)
            AddCoverageIntervals(a, b, primitive, isGeo, intervals);
        return IntervalsCoverUnit(intervals);
    }

    internal static bool TriangleCoveredByQuery(ShapePrimitive triangle, PreparedShapeQuery query)
    {
        List<List<ShapeVertex>> remaining = UncoveredTriangleParts(triangle, query.Primitives);
        if (remaining.Count == 0)
            return true;
        if (query.IsGeo)
            return query.GeoCircles.Count > 0
                && remaining.All(polygon => GeoCircleUnionCoversPolygon(polygon, query.GeoCircles));
        return query.XYCircles.Count > 0
            && remaining.All(polygon => XYCircleUnionCoversPolygon(polygon, query.XYCircles));
    }

    internal static bool TriangleCoveredByPrimitives(ShapePrimitive triangle, IReadOnlyList<ShapePrimitive> primitives)
        => UncoveredTriangleParts(triangle, primitives).Count == 0;

    private static List<List<ShapeVertex>> UncoveredTriangleParts(
        ShapePrimitive triangle,
        IReadOnlyList<ShapePrimitive> primitives)
    {
        double targetArea = Math.Abs(Area(triangle.A, triangle.B, triangle.C));
        if (targetArea == 0)
            return ContainsPoint(primitives, triangle.A)
                ? []
                : [[triangle.A, triangle.B, triangle.C]];

        var remaining = new List<List<ShapeVertex>>(1)
        {
            new() { triangle.A, triangle.B, triangle.C },
        };
        double largest = LargestCoordinate(triangle);
        foreach (ShapePrimitive cover in primitives)
        {
            if (cover.Kind != ShapePrimitiveKind.Triangle)
                continue;
            double minX = Math.Min(cover.A.X, Math.Min(cover.B.X, cover.C.X));
            double maxX = Math.Max(cover.A.X, Math.Max(cover.B.X, cover.C.X));
            double targetMinX = Math.Min(triangle.A.X, Math.Min(triangle.B.X, triangle.C.X));
            double targetMaxX = Math.Max(triangle.A.X, Math.Max(triangle.B.X, triangle.C.X));
            if (maxX < targetMinX || minX > targetMaxX)
                continue;
            if (Math.Max(cover.A.Y, Math.Max(cover.B.Y, cover.C.Y)) < Math.Min(triangle.A.Y, Math.Min(triangle.B.Y, triangle.C.Y))
                || Math.Min(cover.A.Y, Math.Min(cover.B.Y, cover.C.Y)) > Math.Max(triangle.A.Y, Math.Max(triangle.B.Y, triangle.C.Y)))
                continue;
            largest = Math.Max(largest, LargestCoordinate(cover));

            var uncovered = new List<List<ShapeVertex>>();
            foreach (List<ShapeVertex> polygon in remaining)
                SubtractTriangle(polygon, cover, uncovered);
            remaining = uncovered;
            if (remaining.Count == 0)
                return remaining;
        }

        // Cutting along shared sides can leave slivers, as wide as the coordinates are rounded. Anything more is a gap.
        remaining.RemoveAll(polygon => PolygonArea(polygon) <= Math.Min(RoundingError * largest * Extent(polygon), targetArea * 1e-6));
        return remaining;
    }

    private static double LargestCoordinate(ShapePrimitive triangle)
        => Math.Max(LargestCoordinate(triangle.A), Math.Max(LargestCoordinate(triangle.B), LargestCoordinate(triangle.C)));

    private static double LargestCoordinate(ShapeVertex vertex) => Math.Max(Math.Abs(vertex.X), Math.Abs(vertex.Y));

    private static double Extent(List<ShapeVertex> polygon)
        => polygon.Max(static vertex => vertex.X) - polygon.Min(static vertex => vertex.X)
            + polygon.Max(static vertex => vertex.Y) - polygon.Min(static vertex => vertex.Y);

    /// <summary>
    /// Whether the triangles together contain a circle's centre and their outline stays clear of the circle. A side of one
    /// triangle is part of that outline only where no other triangle covers its far side.
    /// </summary>
    private static bool IsInsideOutline(
        IReadOnlyList<ShapePrimitive> primitives,
        ShapeVertex centre,
        bool isGeo,
        Func<ShapeVertex, ShapeVertex, bool> reaches)
    {
        bool containsCentre = false;
        var covered = new List<ParameterInterval>();
        foreach (ShapePrimitive primitive in primitives)
        {
            if (primitive.Kind != ShapePrimitiveKind.Triangle)
                continue;
            containsCentre |= ContainsPoint(primitive, centre);
            for (int i = 0; i < 3; i++)
            {
                if (!IsSourceEdge(primitive, i))
                    continue;
                GetEdge(primitive, i, out ShapeVertex a, out ShapeVertex b);

                // A side along a pole is a single place, and the sides that meet there decide what surrounds it.
                if ((isGeo && IsAlongPole(a, b)) || !reaches(a, b))
                    continue;

                covered.Clear();
                foreach (ShapePrimitive other in primitives)
                {
                    AddFarSideInterval(a, b, other, covered);
                    if (isGeo && IsAlongDateLine(a, b))
                        AddFarSideInterval(a, b, Shift(other, 2 * a.X), covered);
                }
                covered.Sort(static (first, second) => first.Minimum.CompareTo(second.Minimum));
                double coveredUntil = 0;
                foreach (ParameterInterval interval in covered)
                {
                    if (interval.Minimum > coveredUntil + ParameterRounding
                        && reaches(PointAt(a, b, coveredUntil), PointAt(a, b, interval.Minimum)))
                        return false;
                    coveredUntil = Math.Max(coveredUntil, interval.Maximum);
                }
                if (coveredUntil < 1 - ParameterRounding && reaches(PointAt(a, b, coveredUntil), b))
                    return false;
            }
        }
        return containsCentre;
    }

    /// <summary>Adds the part of a triangle's side whose far side another triangle covers. Triangles lie to the left of their sides.</summary>
    private static void AddFarSideInterval(ShapeVertex a, ShapeVertex b, ShapePrimitive other, List<ParameterInterval> intervals)
    {
        if (other.Kind == ShapePrimitiveKind.Triangle
            && (Cross(a, b, other.A) < 0 || Cross(a, b, other.B) < 0 || Cross(a, b, other.C) < 0))
            AddCoverageInterval(a, b, other, intervals);
    }

    private static ShapeVertex PointAt(ShapeVertex a, ShapeVertex b, double t)
        => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static void SubtractTriangle(
        List<ShapeVertex> subject,
        ShapePrimitive clip,
        List<List<ShapeVertex>> uncovered)
    {
        var inside = subject;
        ShapeVertex[] clipVertices = [clip.A, clip.B, clip.C];
        for (int edge = 0; edge < 3 && inside.Count >= 3; edge++)
        {
            ShapeVertex a = clipVertices[edge];
            ShapeVertex b = clipVertices[(edge + 1) % 3];
            List<ShapeVertex> outsidePart = ClipHalfPlane(inside, a, b, keepPositive: false);
            if (outsidePart.Count >= 3 && PolygonArea(outsidePart) > 0)
                uncovered.Add(outsidePart);
            inside = ClipHalfPlane(inside, a, b, keepPositive: true);
        }
        // Any remaining part is inside all three half-planes and is covered by the clip triangle.
    }

    private static List<ShapeVertex> ClipHalfPlane(
        List<ShapeVertex> polygon,
        ShapeVertex a,
        ShapeVertex b,
        bool keepPositive)
    {
        var output = new List<ShapeVertex>(polygon.Count + 1);
        ShapeVertex previous = polygon[^1];
        double previousSide = Cross(a, b, previous);
        bool previousInside = keepPositive ? previousSide >= 0 : previousSide <= 0;
        foreach (ShapeVertex current in polygon)
        {
            double currentSide = Cross(a, b, current);
            bool currentInside = keepPositive ? currentSide >= 0 : currentSide <= 0;
            if (currentInside != previousInside)
                output.Add(IntersectLines(previous, current, a, b));
            if (currentInside)
                output.Add(current);
            previous = current;
            previousSide = currentSide;
            previousInside = currentInside;
        }
        return output;
    }

    private static double PolygonArea(IReadOnlyList<ShapeVertex> polygon)
    {
        if (polygon.Count < 3)
            return 0;
        double area = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            ShapeVertex a = polygon[i];
            ShapeVertex b = polygon[(i + 1) % polygon.Count];
            // Measured from one corner, or a small polygon far from zero would be lost in rounding.
            area += Cross(polygon[0], a, b);
        }
        return Math.Abs(area) / 2;
    }

    private static bool IsSourceEdge(ShapePrimitive primitive, int edge)
        => edge switch
        {
            0 => primitive.EdgeAB,
            1 => primitive.EdgeBC,
            _ => primitive.EdgeCA,
        };

    internal static bool ContainsPoint(GeoCircle circle, double latitude, double longitude)
        => GeoEncodingUtils.HaversineDistance(circle.Latitude, circle.Longitude, latitude, longitude) <= circle.RadiusMetres;

    private static bool IsAlongPole(ShapeVertex a, ShapeVertex b)
        => (a.Y >= 90 && b.Y >= 90) || (a.Y <= -90 && b.Y <= -90);

    private static bool IsAlongDateLine(ShapeVertex a, ShapeVertex b)
        => (a.X >= 180 && b.X >= 180) || (a.X <= -180 && b.X <= -180);

    private static void AddCoverageIntervals(ShapeVertex a, ShapeVertex b, ShapePrimitive cover, bool isGeo, List<ParameterInterval> intervals)
    {
        AddCoverageInterval(a, b, cover, intervals);

        // A line along the Date Line can be covered from its other side.
        if (isGeo && IsAlongDateLine(a, b))
            AddCoverageInterval(a, b, Shift(cover, 2 * a.X), intervals);
    }

    private static void AddCoverageInterval(ShapeVertex a, ShapeVertex b, ShapePrimitive cover, List<ParameterInterval> intervals)
    {
        if (cover.Kind == ShapePrimitiveKind.Point)
        {
            if (Same(a, b) && Same(a, cover.A))
                intervals.Add(new ParameterInterval(0, 1));
            return;
        }
        if (cover.Kind == ShapePrimitiveKind.Line)
        {
            AddCollinearSegmentInterval(a, b, cover.A, cover.B, intervals);
            return;
        }

        double minimum = 0;
        double maximum = 1;
        ShapeVertex[] vertices = [cover.A, cover.B, cover.C];
        for (int i = 0; i < 3; i++)
        {
            ShapeVertex edgeStart = vertices[i];
            ShapeVertex edgeEnd = vertices[(i + 1) % 3];
            double startSide = Cross(edgeStart, edgeEnd, a);
            double endSide = Cross(edgeStart, edgeEnd, b);
            if (startSide < 0 && endSide < 0)
                return;
            if (startSide >= 0 && endSide >= 0)
                continue;

            // The nearer the line is to being parallel to the side, the less exactly the place where they cross is known.
            double crossing = startSide / (startSide - endSide);
            double error = RoundingError * ((Math.Abs(edgeEnd.X - edgeStart.X) * Math.Max(Math.Abs(a.Y - edgeStart.Y), Math.Abs(b.Y - edgeStart.Y)))
                + (Math.Abs(edgeEnd.Y - edgeStart.Y) * Math.Max(Math.Abs(a.X - edgeStart.X), Math.Abs(b.X - edgeStart.X))))
                / Math.Abs(startSide - endSide);
            if (startSide < 0)
                minimum = Math.Max(minimum, crossing - error);
            else
                maximum = Math.Min(maximum, crossing + error);
            if (minimum > maximum)
                return;
        }
        intervals.Add(new ParameterInterval(Math.Clamp(minimum, 0, 1), Math.Clamp(maximum, 0, 1)));
    }

    private static bool IntervalsCoverUnit(List<ParameterInterval> intervals)
    {
        if (intervals.Count == 0)
            return false;
        intervals.Sort(static (first, second) => first.Minimum.CompareTo(second.Minimum));
        double coveredUntil = 0;
        foreach (ParameterInterval interval in intervals)
        {
            // Every interval already allows for its own error.
            if (interval.Minimum > coveredUntil)
                return false;
            coveredUntil = Math.Max(coveredUntil, interval.Maximum);
            if (coveredUntil >= 1)
                return true;
        }
        return false;
    }

    private static void AddCollinearSegmentInterval(ShapeVertex a, ShapeVertex b, ShapeVertex c, ShapeVertex d, List<ParameterInterval> intervals)
    {
        if (Same(a, b))
        {
            if (OnSegment(c, d, a))
                intervals.Add(new ParameterInterval(0, 1));
            return;
        }
        if (Cross(a, b, c) != 0 || Cross(a, b, d) != 0)
            return;
        double denominator = (b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y);
        double first = ((c.X - a.X) * (b.X - a.X) + (c.Y - a.Y) * (b.Y - a.Y)) / denominator;
        double second = ((d.X - a.X) * (b.X - a.X) + (d.Y - a.Y) * (b.Y - a.Y)) / denominator;
        double minimum = Math.Max(0, Math.Min(first, second) - RoundingError);
        double maximum = Math.Min(1, Math.Max(first, second) + RoundingError);
        if (minimum <= maximum)
            intervals.Add(new ParameterInterval(minimum, maximum));
    }

    private static ShapeVertex IntersectLines(ShapeVertex a, ShapeVertex b, ShapeVertex c, ShapeVertex d)
    {
        double abX = b.X - a.X;
        double abY = b.Y - a.Y;
        double cdX = d.X - c.X;
        double cdY = d.Y - c.Y;
        double denominator = abX * cdY - abY * cdX;
        if (denominator == 0)
            return a;
        double t = ((c.X - a.X) * cdY - (c.Y - a.Y) * cdX) / denominator;
        return new ShapeVertex(a.X + (t * abX), a.Y + (t * abY));
    }

    private static bool PointInTriangle(double x, double y, ShapeVertex a, ShapeVertex b, ShapeVertex c)
        => Cross(a, b, x, y) >= 0 && Cross(b, c, x, y) >= 0 && Cross(c, a, x, y) >= 0;

    private static bool OnSegment(ShapeVertex a, ShapeVertex b, ShapeVertex point)
        => Cross(a, b, point) == 0
            && point.X >= Math.Min(a.X, b.X) && point.X <= Math.Max(a.X, b.X)
            && point.Y >= Math.Min(a.Y, b.Y) && point.Y <= Math.Max(a.Y, b.Y);

    private static bool Same(ShapeVertex a, ShapeVertex b)
    {
        if (a.HasPreparedKeys && b.HasPreparedKeys && a.PreparedKind == b.PreparedKind)
        {
            if (a.XKey == b.XKey && a.YKey == b.YKey)
                return true;
            return a.PreparedKind == SpatialFieldKind.GeoShape
                && a.YKey == b.YKey
                && Math.Abs(a.X) == 180
                && Math.Abs(b.X) == 180;
        }
        return a.X == b.X && a.Y == b.Y;
    }

    private static bool IsGeo(ShapeVertex vertex)
        => vertex.HasPreparedKeys && vertex.PreparedKind == SpatialFieldKind.GeoShape;

    private static ShapePrimitive Shift(ShapePrimitive primitive, double longitudeOffset)
        => longitudeOffset == 0
            ? primitive
            : new ShapePrimitive(
                Shift(primitive.A, longitudeOffset),
                Shift(primitive.B, longitudeOffset),
                Shift(primitive.C, longitudeOffset),
                primitive.EdgeAB,
                primitive.EdgeBC,
                primitive.EdgeCA,
                primitive.ValueOrdinal,
                primitive.Kind);

    private static ShapeVertex Shift(ShapeVertex vertex, double longitudeOffset)
        => longitudeOffset == 0
            ? vertex
            : vertex.HasPreparedKeys
                ? new ShapeVertex(vertex.X + longitudeOffset, vertex.Y, vertex.XKey, vertex.YKey, vertex.PreparedKind)
                : new ShapeVertex(vertex.X + longitudeOffset, vertex.Y);

    private static double Cross(ShapeVertex a, ShapeVertex b, ShapeVertex c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static double Cross(ShapeVertex a, ShapeVertex b, double x, double y)
        => (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);

    private static bool SegmentsIntersect(ShapeVertex a, ShapeVertex b, ShapeVertex c, ShapeVertex d)
    {
        double abc = Cross(a, b, c);
        double abd = Cross(a, b, d);
        double cda = Cross(c, d, a);
        double cdb = Cross(c, d, b);
        if (abc == 0 && OnSegment(a, b, c)) return true;
        if (abd == 0 && OnSegment(a, b, d)) return true;
        if (cda == 0 && OnSegment(c, d, a)) return true;
        if (cdb == 0 && OnSegment(c, d, b)) return true;
        return (abc > 0) != (abd > 0) && (cda > 0) != (cdb > 0);
    }

    private static int EdgeCount(ShapePrimitive primitive)
        => primitive.Kind switch
        {
            ShapePrimitiveKind.Point => 0,
            ShapePrimitiveKind.Line => 1,
            _ => 3,
        };

    private static void GetEdge(ShapePrimitive primitive, int index, out ShapeVertex a, out ShapeVertex b)
    {
        if (primitive.Kind == ShapePrimitiveKind.Line)
        {
            a = primitive.A;
            b = primitive.B;
            return;
        }
        switch (index)
        {
            case 0: a = primitive.A; b = primitive.B; break;
            case 1: a = primitive.B; b = primitive.C; break;
            default: a = primitive.C; b = primitive.A; break;
        }
    }

    private static double Area(ShapeVertex a, ShapeVertex b, ShapeVertex c)
        => Cross(a, b, c) / 2;

    private readonly record struct ParameterInterval(double Minimum, double Maximum);
}

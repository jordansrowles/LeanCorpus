using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class ShapeTessellatorTests
{
    [Fact(DisplayName = "Shape tessellation preserves triangle, rectangle and concave polygon area")]
    public void PrepareXY_PolygonsPreserveArea()
    {
        List<ShapePrimitive> triangle = ShapeTessellator.PrepareXY(
            new XYPolygon([new XYPoint(0, 0), new XYPoint(10, 0), new XYPoint(5, 8)]), 0);
        List<ShapePrimitive> rectangle = ShapeTessellator.PrepareXY(new XYRectangle(0, 0, 10, 10), 0);
        List<ShapePrimitive> concave = ShapeTessellator.PrepareXY(
            new XYPolygon(
            [
                new XYPoint(0, 0), new XYPoint(6, 0), new XYPoint(6, 2),
                new XYPoint(2, 2), new XYPoint(2, 6), new XYPoint(0, 6),
            ]), 0);

        Assert.Single(triangle);
        Assert.Equal(40, Area(triangle), precision: 4);
        Assert.Equal(2, rectangle.Count);
        Assert.Equal(100, Area(rectangle), precision: 4);
        Assert.Equal(4, concave.Count);
        Assert.Equal(20, Area(concave), precision: 4);
    }

    [Fact(DisplayName = "Shape tessellation covers holes and retains source-edge provenance")]
    public void PrepareXY_PolygonWithHoleLeavesHoleAndBridgeEdgesInternal()
    {
        var polygon = new XYPolygon(
            [new XYPoint(0, 0), new XYPoint(10, 0), new XYPoint(10, 10), new XYPoint(0, 10)],
            [[new XYPoint(3, 3), new XYPoint(3, 7), new XYPoint(7, 7), new XYPoint(7, 3)]]);

        List<ShapePrimitive> primitives = ShapeTessellator.PrepareXY(polygon, 0);

        Assert.Equal(84, Area(primitives), precision: 4);
        Assert.Equal(8, primitives.Sum(static primitive =>
            (primitive.EdgeAB ? 1 : 0) + (primitive.EdgeBC ? 1 : 0) + (primitive.EdgeCA ? 1 : 0)));
        Assert.All(primitives, static primitive => Assert.Equal(ShapePrimitiveKind.Triangle, primitive.Kind));
        AssertCovers(primitives, static (x, y) => InBox(x, y, 0, 10) && !InBox(x, y, 3, 7));
        AssertEdges(primitives, 56, static (x, y) => OnBox(x, y, 0, 0, 10, 10) || OnBox(x, y, 3, 3, 7, 7));
    }

    [Fact(DisplayName = "Shape tessellation covers strongly concave and multiple-hole polygons")]
    public void PrepareXY_StrongConcavityAndMultipleHolesPreserveSolidArea()
    {
        var stronglyConcave = new XYPolygon(
        [
            new XYPoint(0, 0), new XYPoint(10, 0), new XYPoint(10, 2), new XYPoint(2, 2),
            new XYPoint(2, 8), new XYPoint(10, 8), new XYPoint(10, 10), new XYPoint(0, 10),
        ]);
        var multipleHoles = new XYPolygon(
            [new XYPoint(0, 0), new XYPoint(20, 0), new XYPoint(20, 20), new XYPoint(0, 20)],
            [
                [new XYPoint(2, 2), new XYPoint(2, 4), new XYPoint(4, 4), new XYPoint(4, 2)],
                [new XYPoint(10, 10), new XYPoint(10, 14), new XYPoint(14, 14), new XYPoint(14, 10)],
            ]);

        List<ShapePrimitive> concave = ShapeTessellator.PrepareXY(stronglyConcave, 0);
        List<ShapePrimitive> holed = ShapeTessellator.PrepareXY(multipleHoles, 0);

        Assert.Equal(52, Area(concave), precision: 4);
        Assert.Equal(380, Area(holed), precision: 4);
        AssertCovers(concave, 10, static (x, y) => x < 2 || y < 2 || y > 8);
        AssertCovers(holed, 20, static (x, y) =>
            !(x is > 2 and < 4 && y is > 2 and < 4) && !(x is > 10 and < 14 && y is > 10 and < 14));
        Assert.Equal(12, holed.Sum(static primitive =>
            (primitive.EdgeAB ? 1 : 0) + (primitive.EdgeBC ? 1 : 0) + (primitive.EdgeCA ? 1 : 0)));
        Assert.Equal(holed, ShapeTessellator.PrepareXY(multipleHoles, 0));
    }

    [Fact(DisplayName = "Large concave rings keep their area and edges, the same every time")]
    public void PrepareXY_LargeConcaveRingPreservesAreaAndSourceEdges()
    {
        XYPoint[] vertices = Enumerable.Range(0, 256)
            .Select(index =>
            {
                double angle = 2 * Math.PI * index / 256;
                float radius = (index & 1) == 0 ? 100 : 65;
                return new XYPoint((float)(Math.Cos(angle) * radius), (float)(Math.Sin(angle) * radius));
            })
            .ToArray();
        var polygon = new XYPolygon(vertices);

        List<ShapePrimitive> first = ShapeTessellator.PrepareXY(polygon, 3);
        List<ShapePrimitive> second = ShapeTessellator.PrepareXY(polygon, 3);

        Assert.Equal(vertices.Length - 2, first.Count);
        Assert.Equal(SignedArea(vertices), Area(first), precision: 3);
        Assert.Equal(vertices.Length, first.Sum(static primitive =>
            (primitive.EdgeAB ? 1 : 0) + (primitive.EdgeBC ? 1 : 0) + (primitive.EdgeCA ? 1 : 0)));
        Assert.Equal(first, second);
    }

    [Fact(DisplayName = "Narrow polygons are kept, and a polygon with a hole on its edge is refused")]
    public void PrepareXY_NarrowPolygonAndHoleTouchingFollowTopologyContract()
    {
        var narrow = new XYPolygon(
            [new XYPoint(0, 0), new XYPoint(10, 0), new XYPoint(10, 0.00001f)]);
        List<ShapePrimitive> narrowPrimitives = ShapeTessellator.PrepareXY(narrow, 0);

        Assert.Single(narrowPrimitives);
        Assert.Equal(5e-5, Area(narrowPrimitives), 1e-9);
        Assert.Throws<ArgumentException>(() => new XYPolygon(
            [new XYPoint(0, 0), new XYPoint(10, 0), new XYPoint(10, 10), new XYPoint(0, 10)],
            [[new XYPoint(0, 2), new XYPoint(2, 2), new XYPoint(2, 4), new XYPoint(0, 4)]]));
    }

    [Fact(DisplayName = "A rectangle below the ring area threshold is rejected as a shell")]
    public void PrepareXY_RejectsTinyRectangleShell()
    {
        var rectangle = new XYRectangle(0, 0, 0.0000001f, 0.0000001f);

        Assert.Throws<ArgumentException>("shell", () => ShapeTessellator.PrepareXY(rectangle, 0));
    }

    [Fact(DisplayName = "Shape tessellation removes quantised collinear vertices deterministically")]
    public void PrepareXY_CollinearShellVerticesProduceStablePrimitives()
    {
        var polygon = new XYPolygon(
        [
            new XYPoint(0, 0), new XYPoint(5, 0), new XYPoint(10, 0),
            new XYPoint(10, 10), new XYPoint(0, 10),
        ]);

        List<ShapePrimitive> first = ShapeTessellator.PrepareXY(polygon, 7);
        List<ShapePrimitive> second = ShapeTessellator.PrepareXY(polygon, 7);

        Assert.Equal(2, first.Count);
        Assert.Equal(100, Area(first), precision: 4);
        Assert.Equal(first, second);
        AssertCovers(first, static (x, y) => InBox(x, y, 0, 10));
        Assert.All(first, static primitive => Assert.Equal((uint)7, primitive.ValueOrdinal));
    }

    [Fact(DisplayName = "Geo shape preparation splits Date Line lines, polygons and rectangles")]
    public void PrepareGeo_CrossingGeometryNeverEmitsWorldSpanningPrimitives()
    {
        var line = new GeoLineString([new GeoPoint(0, 170), new GeoPoint(0, -170)]);
        var polygon = new GeoPolygon(
        [
            new GeoPoint(-10, 170), new GeoPoint(-10, -170),
            new GeoPoint(10, -170), new GeoPoint(10, 170),
        ]);
        var rectangle = new GeoRectangle(-10, 170, 10, -170);

        List<ShapePrimitive> linePrimitives = ShapeTessellator.PrepareGeo(line, 0);
        List<ShapePrimitive> polygonPrimitives = ShapeTessellator.PrepareGeo(polygon, 0);
        List<ShapePrimitive> rectanglePrimitives = ShapeTessellator.PrepareGeo(rectangle, 0);

        Assert.Equal(2, linePrimitives.Count);
        Assert.Equal([(-180, -170), (170, 180)], linePrimitives.Select(static primitive =>
            (Math.Round(Math.Min(primitive.A.X, primitive.B.X), 4), Math.Round(Math.Max(primitive.A.X, primitive.B.X), 4))).Order());
        Assert.Equal(400, Area(polygonPrimitives), precision: 3);
        Assert.Equal(400, Area(rectanglePrimitives), precision: 3);
        AssertCovers(polygonPrimitives, static (x, y) => InDateLineBox(x, y, 10));
        AssertCovers(rectanglePrimitives, static (x, y) => InDateLineBox(x, y, 10));
        AssertNoWorldSpanningLongitude(linePrimitives);
        AssertNoWorldSpanningLongitude(polygonPrimitives);
        AssertNoWorldSpanningLongitude(rectanglePrimitives);
    }

    [Fact(DisplayName = "Geo Date Line polygon holes remain uncovered after deterministic seam splitting")]
    public void PrepareGeo_CrossingPolygonWithHolePreservesAreaAndBoundaryFlags()
    {
        var polygon = new GeoPolygon(
            [
                new GeoPoint(-10, 170), new GeoPoint(-10, -170),
                new GeoPoint(10, -170), new GeoPoint(10, 170),
            ],
            [[
                new GeoPoint(-2, 175), new GeoPoint(-2, -175),
                new GeoPoint(2, -175), new GeoPoint(2, 175),
            ]]);

        List<ShapePrimitive> primitives = ShapeTessellator.PrepareGeo(polygon, 0);

        Assert.Equal(360, Area(primitives), precision: 3);
        AssertNoWorldSpanningLongitude(primitives);
        Assert.All(primitives, static primitive => Assert.Equal(ShapePrimitiveKind.Triangle, primitive.Kind));
        AssertCovers(primitives, static (x, y) => InDateLineBox(x, y, 10) && !(Math.Abs(y) < 2 && Math.Abs(x) > 175));
        // The outer ring and the hole, without the line along which they were divided.
        AssertEdges(primitives, 80 + 28, static (x, y) => OnBox(Wrapped(x), y, 170, -10, 190, 10) || OnBox(Wrapped(x), y, 175, -2, 185, 2));
    }

    [Fact(DisplayName = "Shape geometry collections retain one field-value ordinal")]
    public void PrepareXY_CollectionComponentsShareValueOrdinal()
    {
        var collection = new XYGeometryCollection(
        [
            new XYPoint(1, 2),
            new XYLineString([new XYPoint(3, 4), new XYPoint(5, 6)]),
        ]);

        List<ShapePrimitive> primitives = ShapeTessellator.PrepareXY(collection, 9);

        Assert.Equal(2, primitives.Count);
        Assert.All(primitives, static primitive => Assert.Equal((uint)9, primitive.ValueOrdinal));
        Assert.Contains(primitives, static primitive => primitive.Kind == ShapePrimitiveKind.Point);
        Assert.Contains(primitives, static primitive => primitive.Kind == ShapePrimitiveKind.Line);
    }

    [Fact(DisplayName = "Shape fields reject circles and enable Shape DocValues by default")]
    public void ShapeFields_RejectQueryOnlyCirclesAndUseFinalFieldSettings()
    {
        Assert.Throws<ArgumentException>(() => new LatLonShapeField("geo", new GeoCircle(0, 0, 100)));
        Assert.Throws<ArgumentException>(() => new XYShapeField("xy", new XYCircle(0, 0, 1)));
        Assert.Throws<ArgumentException>(() => new LatLonShapeField(
            "geo",
            new GeoGeometryCollection([new GeoPoint(0, 0), new GeoCircle(0, 0, 1)])));

        var field = new XYShapeField("xy", new XYRectangle(0, 0, 1, 1));
        Assert.Equal(FieldType.Binary, field.FieldType);
        Assert.True(field.IsIndexed);
        Assert.False(field.IsStored);
        Assert.True(field.StoreDocValues);
        Assert.False(new XYShapeField("xy-no-dv", new XYRectangle(0, 0, 1, 1), storeDocValues: false).StoreDocValues);
        Assert.Equal(FieldIndexOptions.DocsOnly, field.IndexOptions);

        var geo = new LatLonShapeField("geo", new GeoRectangle(0, 0, 1, 1));
        Assert.Equal((FieldType.Binary, true, false, true, FieldIndexOptions.DocsOnly),
            (geo.FieldType, geo.IsIndexed, geo.IsStored, geo.StoreDocValues, geo.IndexOptions));
        Assert.False(new LatLonShapeField("geo", new GeoRectangle(0, 0, 1, 1), storeDocValues: false).StoreDocValues);
    }

    // Every sampled point inside the shape lies in exactly one triangle, and no other point lies in any.
    private static void AssertCovers(IReadOnlyList<ShapePrimitive> primitives, int size, Func<double, double, bool> inside)
    {
        for (int column = 0; column < size; column++)
        {
            for (int row = 0; row < size; row++)
            {
                double x = column + 0.3719, y = row + 0.6143;
                int containing = primitives.Count(primitive => primitive.Kind == ShapePrimitiveKind.Triangle
                    && Side(primitive.A, primitive.B, x, y) == Side(primitive.B, primitive.C, x, y)
                    && Side(primitive.B, primitive.C, x, y) == Side(primitive.C, primitive.A, x, y));
                Assert.True(containing == (inside(x, y) ? 1 : 0), $"({x}, {y}) lies in {containing} triangles.");
            }
        }

        static bool Side(ShapeVertex from, ShapeVertex to, double x, double y)
            => (to.X - from.X) * (y - from.Y) - (to.Y - from.Y) * (x - from.X) > 0;
    }

    private static double Area(IReadOnlyList<ShapePrimitive> primitives)
    {
        double area = 0;
        foreach (ShapePrimitive primitive in primitives)
            if (primitive.Kind == ShapePrimitiveKind.Triangle)
                area += Math.Abs((primitive.B.X - primitive.A.X) * (primitive.C.Y - primitive.A.Y)
                    - (primitive.B.Y - primitive.A.Y) * (primitive.C.X - primitive.A.X)) / 2;
        return area;
    }

    private static double SignedArea(IReadOnlyList<XYPoint> vertices)
    {
        double area = 0;
        for (int i = 0; i < vertices.Count; i++)
        {
            XYPoint first = vertices[i];
            XYPoint second = vertices[(i + 1) % vertices.Count];
            area += (double)first.X * second.Y - (double)second.X * first.Y;
        }
        return Math.Abs(area) / 2;
    }

    private static void AssertNoWorldSpanningLongitude(IReadOnlyList<ShapePrimitive> primitives)
    {
        foreach (ShapePrimitive primitive in primitives)
        {
            double min = Math.Min(primitive.A.X, Math.Min(primitive.B.X, primitive.C.X));
            double max = Math.Max(primitive.A.X, Math.Max(primitive.B.X, primitive.C.X));
            Assert.InRange(min, -180, 180);
            Assert.InRange(max, -180, 180);
            Assert.True(max - min <= 20.001, $"Primitive longitude span was {max - min} degrees.");
        }
    }

    private static bool InBox(double x, double y, double low, double high) => x > low && x < high && y > low && y < high;

    private static bool InDateLineBox(double x, double y, double height) => Math.Abs(x) > 170 && Math.Abs(y) < height;

    /// <summary>The longitude counted on past 180 degrees.</summary>
    private static double Wrapped(double x) => x < 0 ? x + 360 : x;

    private static bool OnBox(double x, double y, double left, double bottom, double right, double top)
    {
        const double near = 1e-4;
        bool within = x > left - near && x < right + near && y > bottom - near && y < top + near;
        return within && (Math.Abs(x - left) < near || Math.Abs(x - right) < near || Math.Abs(y - bottom) < near || Math.Abs(y - top) < near);
    }

    /// <summary>Every point inside is covered by one triangle, and every other point by none.</summary>
    private static void AssertCovers(IReadOnlyList<ShapePrimitive> primitives, Func<double, double, bool> inside)
    {
        double left = primitives.Min(static p => Math.Min(p.A.X, Math.Min(p.B.X, p.C.X))), right = primitives.Max(static p => Math.Max(p.A.X, Math.Max(p.B.X, p.C.X)));
        double bottom = primitives.Min(static p => Math.Min(p.A.Y, Math.Min(p.B.Y, p.C.Y))), top = primitives.Max(static p => Math.Max(p.A.Y, Math.Max(p.B.Y, p.C.Y)));
        for (int column = 0; column < 97; column++)
        {
            for (int row = 0; row < 89; row++)
            {
                double x = left + ((column + 0.4142) / 97 * (right - left)), y = bottom + ((row + 0.7321) / 89 * (top - bottom));
                Assert.Equal((x, y, inside(x, y) ? 1 : 0), (x, y, primitives.Count(p => Holds(p, x, y))));
            }
        }
    }

    private static bool Holds(ShapePrimitive triangle, double x, double y)
    {
        double ab = Side(triangle.A, triangle.B), bc = Side(triangle.B, triangle.C), ca = Side(triangle.C, triangle.A);
        return (ab > 0 && bc > 0 && ca > 0) || (ab < 0 && bc < 0 && ca < 0);

        double Side(ShapeVertex from, ShapeVertex to) => ((to.X - from.X) * (y - from.Y)) - ((to.Y - from.Y) * (x - from.X));
    }

    /// <summary>The edges marked as edges of the shape lie on it, and are as long as it is round.</summary>
    private static void AssertEdges(IReadOnlyList<ShapePrimitive> primitives, double length, Func<double, double, bool> onShape)
    {
        double total = 0;
        foreach (ShapePrimitive primitive in primitives)
        {
            foreach (var (marked, from, to) in new[]
                     {
                         (primitive.EdgeAB, primitive.A, primitive.B),
                         (primitive.EdgeBC, primitive.B, primitive.C),
                         (primitive.EdgeCA, primitive.C, primitive.A),
                     })
            {
                if (!marked)
                    continue;
                total += Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
                foreach (double part in new[] { 0, 0.3, 0.5, 1 })
                    Assert.True(onShape(from.X + (part * (to.X - from.X)), from.Y + (part * (to.Y - from.Y))), $"{from} to {to}");
            }
        }

        Assert.Equal(length, total, precision: 3);
    }
}

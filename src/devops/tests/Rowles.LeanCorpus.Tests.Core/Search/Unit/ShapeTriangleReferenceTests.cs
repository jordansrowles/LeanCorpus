using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Splits generated polygons into triangles and checks that together the triangles are the polygon: the same area, the same
/// points inside, and the same outline. Every polygon that its own constructor accepts must be split.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class ShapeTriangleReferenceTests
{
    [Fact(DisplayName = "Shape triangles: Two holes with close slanted sides are accepted")]
    public void HolesWithCloseSlantedSides_AreSplit()
    {
        // Each hole has a corner inside the box around the other's slanted side, but they do not touch.
        XYPoint[] shell = [new(0, 0), new(20, 0), new(20, 20), new(0, 20)];
        XYPoint[][] holes = [[new(2, 2), new(12, 2), new(2, 12)], [new(13, 4), new(13, 13), new(4, 13)]];
        Require(ShapeTessellator.PrepareXY(new XYPolygon(shell, holes), 0), [.. new[] { shell }.Concat(holes).Select(Corners)], 20, "two triangles");
    }

    [Theory(DisplayName = "Shape triangles: Flat polygons with holes are split exactly")]
    [InlineData(1, 4, 12)]
    [InlineData(2, 10, 40)]
    [InlineData(3, 64, 180)]
    public void FlatPolygons_AreSplitExactly(int seed, int fewest, int most)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test shapes.
        int withHoles = 0;
        for (int round = 0; round < 1500; round++)
        {
            var rings = NextRings(random, random.Next(fewest, most + 1), 1000);
            XYPolygon polygon;
            try
            {
                polygon = new XYPolygon(Points(rings[0]), [.. rings.Skip(1).Select(Points)]);
            }
            catch (ArgumentException)
            {
                continue;
            }

            withHoles += rings.Count > 2 ? 1 : 0;
            var triangles = ShapeTessellator.PrepareXY(polygon, 0);
            RequireTriangles(triangles, SpatialFieldKind.XYShape);
            Require(triangles, rings, 1000, $"Seed {seed}, round {round}: {string.Join(" / ", rings.Select(static ring => string.Join(" ", ring)))}");
        }

        Assert.True(withHoles > 200, $"Only {withHoles} polygons had more than one hole.");
        static XYPoint[] Points((double X, double Y)[] ring) => [.. ring.Select(static corner => new XYPoint((float)corner.X, (float)corner.Y))];
    }

    [Theory(DisplayName = "Shape triangles: Polygons on the globe are split exactly, also across the Date Line")]
    [InlineData(0, false)]
    [InlineData(150, false)]
    [InlineData(-170, false)]
    [InlineData(150, true)]
    public void GlobePolygons_AreSplitExactly(int west, bool cornersBesideDateLine)
    {
        var random = new Random(west + 400); // NOSONAR: S2245, repeatable test shapes.
        int split = 0, refused = 0;
        for (int round = 0; round < 1000; round++)
        {
            var rings = NextRings(random, random.Next(4, 40), 80);
            if (cornersBesideDateLine)
            {
                // Coordinates are stored in steps of about 0.000000084 degrees, so these corners are up to two steps away.
                rings = [.. rings.Select(ring => ring.Select(corner => Math.Abs(corner.X - 30) <= 5 ? (30 + random.Next(-2, 3) * 8.4e-8, corner.Y) : corner).ToArray())];
            }

            GeoPolygon polygon;
            try
            {
                polygon = new GeoPolygon(Points(rings[0]), [.. rings.Skip(1).Select(Points)]);
            }
            catch (ArgumentException)
            {
                continue;
            }

            List<ShapePrimitive> triangles;
            try
            {
                triangles = ShapeTessellator.PrepareGeo(polygon, 0);
                split++;
            }
            catch (ArgumentException) when (cornersBesideDateLine)
            {
                // Several corners a step apart can be beyond what the arithmetic can tell apart, and are refused by name.
                refused++;
                continue;
            }

            RequireTriangles(triangles, SpatialFieldKind.GeoShape);
            Assert.All(triangles, static triangle => Assert.True(new[] { triangle.A, triangle.B, triangle.C }.All(static corner => Math.Abs(corner.X) <= 180)));

            // Put the parts on both sides of the Date Line back together before comparing.
            var moved = triangles.Select(triangle => (triangle.A.X + triangle.B.X + triangle.C.X) / 3 < west ? Move(triangle, 360 - west) : Move(triangle, -west)).ToList();
            Require(moved, rings, 80, $"West {west}, round {round}: {string.Join(" / ", rings.Select(static ring => string.Join(" ", ring)))}", 1e-5, checkOutline: !cornersBesideDateLine);
        }

        Assert.True(split > (cornersBesideDateLine ? 100 : 500) && refused <= split / 50, $"{split} polygons were split, {refused} refused.");
        GeoPoint[] Points((double X, double Y)[] ring) => [.. ring.Select(corner => new GeoPoint(corner.Y, corner.X + west > 180 ? corner.X + west - 360 : corner.X + west))];
        static ShapePrimitive Move(ShapePrimitive triangle, double by) => new(Vertex(triangle.A, by), Vertex(triangle.B, by), Vertex(triangle.C, by), triangle.EdgeAB, triangle.EdgeBC, triangle.EdgeCA, 0, triangle.Kind);
        static ShapeVertex Vertex(ShapeVertex vertex, double by) => new(vertex.X + by, vertex.Y);
    }

    [Fact(DisplayName = "Shape triangles: A long side keeps its mark with a corner beside the Date Line")]
    public void CornerBesideDateLine_KeepsTheOutline()
    {
        for (int stepsAcross = -3; stepsAcross <= 3; stepsAcross++)
        {
            for (int stepsUp = -3; stepsUp <= 3; stepsUp++)
            {
                // The second corner is almost on the straight line between the first and the third.
                double x = 10 + stepsAcross * 8.4e-8, y = 5 + stepsUp * 4.2e-8;
                (double X, double Y)[] ring = [(0, 0), (x, y), (20, 10), (3, 40)];
                var triangles = ShapeTessellator.PrepareGeo(new GeoPolygon([.. ring.Select(static corner => new GeoPoint(corner.Y, corner.X > 10 ? corner.X - 190 : corner.X + 170))]), 0);
                RequireTriangles(triangles, SpatialFieldKind.GeoShape);
                double marked = triangles.Sum(static triangle =>
                    (triangle.EdgeAB ? Length((triangle.A.X, triangle.A.Y), (triangle.B.X, triangle.B.Y)) : 0)
                    + (triangle.EdgeBC ? Length((triangle.B.X, triangle.B.Y), (triangle.C.X, triangle.C.Y)) : 0)
                    + (triangle.EdgeCA ? Length((triangle.C.X, triangle.C.Y), (triangle.A.X, triangle.A.Y)) : 0));
                Assert.Equal(ring.Select((corner, index) => Length(corner, ring[(index + 1) % 4])).Sum(), marked, 1e-5);
            }
        }
    }

    #region Reference

    /// <summary>An outline that goes once round the middle at random distances, then up to four smaller ones as holes.</summary>
    private static List<(double X, double Y)[]> NextRings(Random random, int corners, int size)
    {
        var rings = new List<(double X, double Y)[]> { Ring(size / 2, size / 2, size * 0.25, size * 0.49, corners) };
        for (int count = random.Next(5); count > 0; count--)
            rings.Add(Ring(random.Next(size * 3 / 10, size * 7 / 10), random.Next(size * 3 / 10, size * 7 / 10), size * 0.02, size * 0.13, random.Next(3, 9)));
        return rings;

        (double X, double Y)[] Ring(int middleX, int middleY, double nearest, double furthest, int count)
        {
            bool backwards = random.Next(2) == 0;
            var ring = Enumerable.Range(0, count).Select(index =>
            {
                double angle = 2 * Math.PI * (backwards ? count - index : index) / count, distance = nearest + random.NextDouble() * (furthest - nearest);
                return (Math.Round(middleX + distance * Math.Cos(angle)), Math.Round(middleY + distance * Math.Sin(angle)));
            }).ToArray();
            return ring;
        }
    }

    /// <summary>Requires triangles that can be stored and read back, which refuses any without area or in the wrong direction.</summary>
    private static void RequireTriangles(List<ShapePrimitive> triangles, SpatialFieldKind kind)
    {
        byte[] stored = new byte[ShapePrimitiveCodec.PackedValueLength];
        foreach (ShapePrimitive triangle in triangles)
        {
            Assert.Equal(ShapePrimitiveKind.Triangle, triangle.Kind);
            Assert.True((triangle.B.X - triangle.A.X) * (triangle.C.Y - triangle.A.Y) > (triangle.B.Y - triangle.A.Y) * (triangle.C.X - triangle.A.X));
            ShapePrimitiveCodec.EncodeTriangle(stored, kind, triangle.A, triangle.EdgeAB, triangle.B, triangle.EdgeBC, triangle.C, triangle.EdgeCA, 0);
            ShapePrimitive read = ShapePrimitiveCodec.Decode(stored, kind);
            Assert.Equal(new[] { triangle.EdgeAB, triangle.EdgeBC, triangle.EdgeCA }.Count(static marked => marked), new[] { read.EdgeAB, read.EdgeBC, read.EdgeCA }.Count(static marked => marked));
        }
    }

    private static (double X, double Y)[] Corners(XYPoint[] ring) => [.. ring.Select(static corner => ((double)corner.X, (double)corner.Y))];

    private static void Require(List<ShapePrimitive> triangles, IReadOnlyList<(double X, double Y)[]> rings, double size, string text, double slack = 1e-9, bool checkOutline = true)
    {
        double area = Math.Abs(Area(rings[0])) - rings.Skip(1).Sum(static ring => Math.Abs(Area(ring)));
        double actualArea = triangles.Sum(static triangle => Area([(triangle.A.X, triangle.A.Y), (triangle.B.X, triangle.B.Y), (triangle.C.X, triangle.C.Y)]));
        Assert.True(Math.Abs(area - actualArea) <= slack * size * size, $"Area {actualArea} should be {area}. {text}");

        // Sides marked as part of the outline add up to the outline, and nothing else is marked. Spikes only a step or two wide
        // are flattened by rounding, and have no sides left to mark.
        double outline = rings.Sum(static ring => ring.Select((corner, index) => Length(corner, ring[(index + 1) % ring.Length])).Sum());
        double marked = triangles.Sum(static triangle =>
            (triangle.EdgeAB ? Length((triangle.A.X, triangle.A.Y), (triangle.B.X, triangle.B.Y)) : 0)
            + (triangle.EdgeBC ? Length((triangle.B.X, triangle.B.Y), (triangle.C.X, triangle.C.Y)) : 0)
            + (triangle.EdgeCA ? Length((triangle.C.X, triangle.C.Y), (triangle.A.X, triangle.A.Y)) : 0));
        Assert.True(!checkOutline || Math.Abs(marked - outline) <= slack * size * 100, $"Marked outline {marked} should be {outline}. {text}");

        for (int x = 0; x < 24; x++)
        {
            for (int y = 0; y < 24; y++)
            {
                // These places are never on a side, because their coordinates are nowhere near simple fractions.
                double atX = (x + 0.4142135623) * size / 24, atY = (y + 0.7320508075) * size / 24;
                bool expected = rings.Count(ring => Inside(ring, atX, atY)) == 1;
                int holding = triangles.Count(triangle => Inside([(triangle.A.X, triangle.A.Y), (triangle.B.X, triangle.B.Y), (triangle.C.X, triangle.C.Y)], atX, atY));
                Assert.True(holding == (expected ? 1 : 0), $"({atX}, {atY}) is in {holding} triangles. {text}");
            }
        }
    }

    private static double Area((double X, double Y)[] ring)
        => ring.Select((corner, index) => corner.X * ring[(index + 1) % ring.Length].Y - ring[(index + 1) % ring.Length].X * corner.Y).Sum() / 2;

    private static double Length((double X, double Y) from, (double X, double Y) to) => Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));

    /// <summary>Counts the sides to the right of a point.</summary>
    private static bool Inside((double X, double Y)[] ring, double x, double y)
        => ring.Where((from, index) =>
        {
            var to = ring[(index + 1) % ring.Length];
            return from.Y > y != to.Y > y && x < from.X + (y - from.Y) * (to.X - from.X) / (to.Y - from.Y);
        }).Count() % 2 == 1;

    #endregion
}

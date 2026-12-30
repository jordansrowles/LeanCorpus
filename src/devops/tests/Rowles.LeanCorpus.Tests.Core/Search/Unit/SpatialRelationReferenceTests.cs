using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Compares the shape relations with a reference that only asks which points of a fine grid each shape holds. The shapes
/// have whole-number corners and horizontal, vertical or diagonal edges, so every corner, edge and area that two or more of
/// them can make together holds a point of the grid of quarters, and the reference is exact.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class SpatialRelationReferenceTests
{
    private const int Size = 6;

    #region Flat shapes

    /// <summary>Slants and stretches the plane, which gives edges of every angle and changes no relation.</summary>
    private static readonly (int A, int B, int C, int D)[] Slants = [(1, 0, 0, 1), (3, 1, 1, 4), (5, -2, 3, 2), (-2, 1, 1, 3)];

    [Theory(DisplayName = "Spatial relations: Flat shapes match a grid of points")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FlatShapes_MatchTheGrid(int slant)
    {
        var random = new Random(slant + 1); // NOSONAR: S2245, repeatable test shapes.
        var seen = new Dictionary<(SpatialRelation, bool), int>();
        for (int round = 0; round < 6000; round++)
        {
            Shape value = NextShape(random, slant), query = NextShape(random, slant);
            var prepared = PreparedShapeQuery.Prepare(new XYShapeQuery("field", SpatialRelation.Intersects, query.Geometry));
            Compare(prepared, ShapeTessellator.PrepareXY(value.Geometry, 0), value.Points, query.Points, seen, $"Round {round}, value {value.Text}, query {query.Text}");
        }

        // Every relation must have been seen both to hold and not to hold, often.
        Assert.Equal(6, seen.Count);
        Assert.All(seen, static pair => Assert.True(pair.Value > 100, $"{pair.Key} was seen {pair.Value} times."));
    }

    private static Shape NextShape(Random random, int slant)
    {
        int parts = random.Next(4) == 0 ? random.Next(2, 5) : 1;
        var shapes = Enumerable.Range(0, parts).Select(_ => NextPart(random, slant)).ToArray();
        return parts == 1
            ? shapes[0]
            : new Shape(new XYGeometryCollection([.. shapes.Select(static shape => shape.Geometry)]), [.. shapes.SelectMany(static shape => shape.Points)], string.Join(" + ", shapes.Select(static shape => shape.Text)));
    }

    private static Shape NextPart(Random random, int slant)
    {
        (int a, int b, int c, int d) = Slants[slant];
        XYPoint Place(int x, int y) => new(a * x + b * y, c * x + d * y);
        int kind = random.Next(6), size = random.Next(1, Size + 1), left = random.Next(Size - size + 1), top = random.Next(Size - size + 1);
        int right = left + size, bottom = top + size;
        (int X, int Y)[] shell = kind switch
        {
            0 => [(left, top)],
            1 => random.Next(4) switch
            {
                0 => [(left, top), (right, top)],
                1 => [(left, top), (left, bottom)],
                2 => [(left, top), (right, bottom)],
                _ => [(right, top), (left, bottom), (right, bottom)],
            },
            2 => random.Next(4) switch
            {
                0 => [(left, top), (right, top), (left, bottom)],
                1 => [(left, top), (right, top), (right, bottom)],
                2 => [(right, top), (right, bottom), (left, bottom)],
                _ => [(left, top), (right, bottom), (left, bottom)],
            },
            // An L shape, which is not convex.
            3 when size > 1 => [(left, top), (right, top), (right, top + 1), (left + 1, top + 1), (left + 1, bottom), (left, bottom)],
            _ => [(left, top), (right, top), (right, bottom), (left, bottom)],
        };
        (int X, int Y)[] hole = kind == 5 && size > 2 ? [(left + 1, top + 1), (right - 1, top + 1), (right - 1, bottom - 1), (left + 1, bottom - 1)] : [];
        XYPoint[] placed = [.. shell.Select(corner => Place(corner.X, corner.Y))];
        IXYGeometry geometry = kind switch
        {
            0 => placed[0],
            1 => new XYLineString(placed),
            _ when slant == 0 && kind == 4 => new XYRectangle(left, top, right, bottom),
            _ => new XYPolygon(placed, hole.Length == 0 ? [] : [[.. hole.Select(corner => Place(corner.X, corner.Y))]]),
        };
        var points = new HashSet<(int, int)>();
        for (int x = 0; x <= Size * 4; x++)
        {
            for (int y = 0; y <= Size * 4; y++)
            {
                bool inside = OnEdge(shell, x, y, closed: kind > 1)
                    || kind > 1 && Within(shell, x, y) && (hole.Length == 0 || !Within(hole, x, y) || OnEdge(hole, x, y, closed: true));
                if (inside)
                    points.Add((x, y));
            }
        }

        return new Shape(geometry, points, $"{geometry.GetType().Name}[{string.Join(" ", shell)}{(hole.Length == 0 ? "" : " hole " + string.Join(" ", hole))}]");
    }

    /// <summary>Whether a grid point, in quarters, lies on one of the edges between the corners.</summary>
    private static bool OnEdge((int X, int Y)[] corners, int x, int y, bool closed)
    {
        if (corners.Length == 1)
            return (corners[0].X * 4, corners[0].Y * 4) == (x, y);
        return Enumerable.Range(0, closed ? corners.Length : corners.Length - 1).Any(index =>
        {
            (int fromX, int fromY) = corners[index];
            (int toX, int toY) = corners[(index + 1) % corners.Length];
            int steps = 4 * Math.Max(Math.Abs(toX - fromX), Math.Abs(toY - fromY));
            return Enumerable.Range(0, steps + 1).Any(step => fromX * 4 + Math.Sign(toX - fromX) * step == x && fromY * 4 + Math.Sign(toY - fromY) * step == y);
        });
    }

    /// <summary>Counts the edges to the right of a point that is not on an edge.</summary>
    private static bool Within((int X, int Y)[] corners, int x, int y)
    {
        bool inside = false;
        for (int index = 0; index < corners.Length; index++)
        {
            (int fromX, int fromY) = corners[index];
            (int toX, int toY) = corners[(index + 1) % corners.Length];
            if (fromY * 4 > y != toY * 4 > y && x < fromX * 4 + (y - fromY * 4) * (toX - fromX) / (double)(toY - fromY))
                inside = !inside;
        }

        return inside;
    }

    private sealed record Shape(IXYGeometry Geometry, HashSet<(int, int)> Points, string Text);

    #endregion

    #region Shapes on the globe

    [Fact(DisplayName = "Spatial relations: Boxes all round the world match a grid of points")]
    public void WorldBoxes_MatchTheGrid()
    {
        var random = new Random(9); // NOSONAR: S2245, repeatable test shapes.
        var seen = new Dictionary<(SpatialRelation, bool), int>();
        for (int round = 0; round < 12000; round++)
        {
            (IGeoGeometry value, HashSet<(int, int)> valuePoints, string valueText) = NextBoxes(random);
            (IGeoGeometry query, HashSet<(int, int)> queryPoints, string queryText) = NextBoxes(random);
            var prepared = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Intersects, query));
            Compare(prepared, ShapeTessellator.PrepareGeo(value, 0), valuePoints, queryPoints, seen, $"Round {round}, value {valueText}, query {queryText}");
        }

        Assert.Equal(6, seen.Count);
        Assert.All(seen, static pair => Assert.True(pair.Value > 100, $"{pair.Key} was seen {pair.Value} times."));
    }

    /// <summary>One to three boxes with corners at every 30 degrees, some without width or height and some over the Date Line.</summary>
    private static (IGeoGeometry Geometry, HashSet<(int, int)> Points, string Text) NextBoxes(Random random)
    {
        var points = new HashSet<(int, int)>();
        var boxes = new List<IGeoGeometry>();
        for (int count = random.Next(3) == 0 ? random.Next(2, 4) : 1; count > 0; count--)
        {
            int west = random.Next(13), east = random.Next(13), south = random.Next(7), north = random.Next(south, 7);
            boxes.Add(new GeoRectangle(south * 30 - 90, west * 30 - 180, north * 30 - 90, east * 30 - 180));
            for (int x = west * 2; x <= (east < west ? east + 12 : east) * 2; x++)
            {
                for (int y = south * 2; y <= north * 2; y++)
                    points.Add((x % 24, y));
            }
        }

        return (boxes.Count == 1 ? boxes[0] : new GeoGeometryCollection(boxes), points, string.Join(" + ", boxes));
    }

    #endregion

    [Fact(DisplayName = "Spatial relations: Storing a stored coordinate again does not move it")]
    public void StoredCoordinates_StayWhereTheyAre()
    {
        var random = new Random(10); // NOSONAR: S2245, repeatable test coordinates.
        foreach (int stored in Enumerable.Range(0, 100_000).Select(_ => random.Next(int.MinValue, int.MaxValue)).Append(int.MinValue).Append(int.MaxValue))
        {
            Assert.Equal(stored, GeoEncodingUtils.EncodeLat(GeoEncodingUtils.DecodeLat(stored)));
            Assert.Equal(stored, GeoEncodingUtils.EncodeLon(GeoEncodingUtils.DecodeLon(stored)));
            Assert.Equal(stored, GeoEncodingUtils.EncodeLatCeil(GeoEncodingUtils.DecodeLat(stored)));
            Assert.Equal(stored, GeoEncodingUtils.EncodeLonCeil(GeoEncodingUtils.DecodeLon(stored)));
        }
    }

    [Fact(DisplayName = "Spatial relations: Boxes with any coordinates hold their own corners and edges")]
    public void AnyBox_HoldsItsOwnCorners()
    {
        var random = new Random(11); // NOSONAR: S2245, repeatable test shapes.
        for (int round = 0; round < 5000; round++)
        {
            double west = random.NextDouble() * 300 - 180, south = random.NextDouble() * 150 - 90, east = west + random.NextDouble() * (180 - west), north = south + random.NextDouble() * (90 - south);
            var box = new GeoRectangle(south, west, north, east);
            var polygon = new GeoPolygon([new(south, west), new(south, east), new(north, east), new(north, west)]);
            string text = $"S{south} W{west} N{north} E{east}";
            // A polygon side always goes the short way round, so a wider box has no polygon with the same four corners.
            foreach (IGeoGeometry shape in east - west < 180 ? new IGeoGeometry[] { box, polygon } : [box])
            {
                var query = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Intersects, shape));
                foreach (var corner in new GeoPoint[] { new(south, west), new(south, east), new(north, east), new(north, west) })
                    Assert.True(ShapeTessellator.PrepareGeo(corner, 0).All(query.Covers), $"{corner} is on the edge of {text}");
                Assert.True(ShapeTessellator.PrepareGeo(box, 0).All(query.Covers), $"The box is inside its own outline: {text}");
            }
        }
    }

    [Fact(DisplayName = "Spatial relations: Boxes over the Date Line hold their own corners")]
    public void BoxOverTheDateLine_HoldsItsOwnCorners()
    {
        var random = new Random(12); // NOSONAR: S2245, repeatable test shapes.
        for (int round = 0; round < 5000; round++)
        {
            double west = round == 0 ? 170 : random.NextDouble() * 180, east = round == 0 ? -127.84 : random.NextDouble() * 180 - 180;
            var box = new GeoRectangle(-10, west, 10, east);
            var query = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Intersects, box));
            foreach (double longitude in new[] { west, east, 180, -180 })
                Assert.True(ShapeTessellator.PrepareGeo(new GeoPoint(0, longitude), 0).All(query.Covers), $"{longitude:R} is in W{west:R} E{east:R}");
        }
    }

    #region Circles

    [Theory(DisplayName = "Spatial relations: A gap that is small beside the shapes around it is noticed")]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public void GapBesideLongEdges_IsNoticed(float half, bool covered)
    {
        const float h = 68_719_476_736f;
        IXYGeometry[] boxes = half == 0
            ? [new XYRectangle(-2, -h, 0, h), new XYRectangle(0, -h, 2, 0), new XYRectangle(0, 0, 2, h)]
            : [new XYRectangle(-2, -h, 0, h), new XYRectangle(0, -h, 2, -half), new XYRectangle(0, half, 2, h)];
        var query = PreparedShapeQuery.Prepare(new XYShapeQuery("field", SpatialRelation.Contains, new XYCircle(-0.25f, 0, 0.5f)));
        Assert.Equal(covered, query.WithinRelation(ShapeTessellator.PrepareXY(new XYGeometryCollection(boxes), 0)) == SpatialWithinRelation.Candidate);
    }

    [Fact(DisplayName = "Spatial relations: Flat circles match a fine grid of points")]
    public void FlatCircles_MatchTheGrid()
    {
        var random = new Random(4); // NOSONAR: S2245, repeatable test shapes.
        var outcomes = new Dictionary<(string, bool), int>();
        for (int round = 0; round < 1500; round++)
        {
            Shape value = NextPart(random, 0);
            var circles = Enumerable.Range(0, random.Next(1, 4)).Select(_ => new XYCircle(random.Next(13) / 2f, random.Next(13) / 2f, random.Next(1, 14) / 2f)).ToArray();
            bool Held((int X, int Y) point, double grow) => circles.Any(circle => Math.Sqrt(Math.Pow(point.X / 4d - circle.X, 2) + Math.Pow(point.Y / 4d - circle.Y, 2)) <= circle.Radius + grow);
            var prepared = PreparedShapeQuery.Prepare(new XYShapeQuery("field", SpatialRelation.Intersects, circles.Length == 1 ? circles[0] : new XYGeometryCollection([.. circles])));
            CompareCircles(prepared, ShapeTessellator.PrepareXY(value.Geometry, 0), value.Points, Held, 0.18, outcomes, $"Round {round}, value {value.Text}, circles {string.Join(" ", circles.Select(static circle => $"({circle.X},{circle.Y}) {circle.Radius}"))}");
        }

        RequireOutcomes(outcomes);
    }

    [Fact(DisplayName = "Spatial relations: Circles on the globe match a fine grid of points")]
    public void GlobeCircles_MatchTheGrid()
    {
        var random = new Random(5); // NOSONAR: S2245, repeatable test shapes.
        var outcomes = new Dictionary<(string, bool), int>();
        for (int round = 0; round < 4000; round++)
        {
            int west = random.Next(-180, 180), south = random.Next(-90, 80), width = random.Next(1, 340), height = random.Next(1, 90 - south + 1);
            int east = west + width > 180 ? west + width - 360 : west + width;
            var box = new GeoRectangle(south, west, south + height, east);

            // Every other shape is the box's diagonal, which must be short enough not to go round the other way.
            bool line = round % 2 == 0;
            if (line && width >= 180)
                continue;
            int parts = line ? 1600 : 40;
            var points = new HashSet<(int, int)>();
            for (int x = 0; x <= parts; x++)
            {
                for (int y = line ? x : 0; y <= (line ? x : parts); y++)
                    points.Add((x, y));
            }

            var circles = Enumerable.Range(0, random.Next(1, 4)).Select(_ => new GeoCircle(random.Next(-90, 91), random.Next(-180, 181), random.Next(1, 200) * 100_000d)).ToArray();
            bool Held((int X, int Y) point, double grow) => circles.Any(circle => GeoEncodingUtils.HaversineDistance(circle.Latitude, circle.Longitude, south + height * point.Y / (double)parts, west + width * point.X / (double)parts) <= circle.RadiusMetres + grow);

            // No point of the box is further than this from the nearest point of the grid.
            double gap = 111_300d * Math.Sqrt(width * width + height * height) / (2 * parts);
            var prepared = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Intersects, circles.Length == 1 ? circles[0] : new GeoGeometryCollection([.. circles])));
            CompareCircles(prepared, ShapeTessellator.PrepareGeo(line ? new GeoLineString([new GeoPoint(south, west), new GeoPoint(south + height, east)]) : box, 0), points, Held, gap, outcomes, $"Round {round}, {(line ? "line" : "box")} S{south} W{west} N{south + height} E{east}, circles {string.Join(" ", circles.Select(static circle => $"({circle.Latitude},{circle.Longitude}) {circle.RadiusMetres}"))}");
        }

        RequireOutcomes(outcomes);
    }

    [Fact(DisplayName = "Spatial relations: A circle on the globe ends at its radius")]
    public void GlobeCircles_EndAtTheirRadius()
    {
        var random = new Random(8); // NOSONAR: S2245, repeatable test places.
        for (int round = 0; round < 4000; round++)
        {
            var centre = new GeoPoint(random.NextDouble() * 180 - 90, random.NextDouble() * 360 - 180);
            var place = new GeoPoint(random.NextDouble() * 180 - 90, random.NextDouble() * 360 - 180);
            double distance = GlobeDistance(centre, place);
            foreach (double part in new[] { 0.999, 1.001 })
            {
                var query = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Intersects, new GeoCircle(centre.Latitude, centre.Longitude, distance * part)));
                Assert.True((part > 1) == ShapeTessellator.PrepareGeo(place, 0).Any(query.Intersects), $"Round {round}, {part} of {distance} m from {centre} to {place}");
            }
        }
    }

    /// <summary>The distance along the globe from the angle between two directions, not from the engine's formula.</summary>
    private static double GlobeDistance(GeoPoint a, GeoPoint b)
    {
        static (double X, double Y, double Z) Direction(GeoPoint point)
        {
            var (sinLat, cosLat) = Math.SinCos(point.Latitude * Math.PI / 180);
            var (sinLon, cosLon) = Math.SinCos(point.Longitude * Math.PI / 180);
            return (cosLat * cosLon, cosLat * sinLon, sinLat);
        }

        var (ax, ay, az) = Direction(a);
        var (bx, by, bz) = Direction(b);
        var (cx, cy, cz) = (ay * bz - az * by, az * bx - ax * bz, ax * by - ay * bx);
        return 6_371_000d * Math.Atan2(Math.Sqrt(cx * cx + cy * cy + cz * cz), ax * bx + ay * by + az * bz);
    }

    [Theory(DisplayName = "Spatial relations: A flat shape holds a circle when it holds all its points")]
    [InlineData(1)]
    [InlineData(2)]
    public void FlatShapes_HoldCircles(int parts)
    {
        var random = new Random(6 + parts); // NOSONAR: S2245, repeatable test shapes.
        int held = 0, refused = 0;
        for (int round = 0; round < 4000; round++)
        {
            Shape[] shapes = [.. Enumerable.Range(0, parts).Select(_ => NextPart(random, 0))];
            var points = shapes.SelectMany(static shape => shape.Points).ToHashSet();
            IXYGeometry geometry = parts == 1 ? shapes[0].Geometry : new XYGeometryCollection([.. shapes.Select(static shape => shape.Geometry)]);
            var circle = new XYCircle(random.Next(13) / 2f, random.Next(13) / 2f, random.Next(0, 10) / 4f);
            // Any gap between the shapes holds a point of the grid no further than 0.56 from the rest of the gap.
            bool Holds(double grow) => Enumerable.Range(-12, 49).All(x => Enumerable.Range(-12, 49).All(y =>
                Math.Sqrt(Math.Pow(x / 4d - circle.X, 2) + Math.Pow(y / 4d - circle.Y, 2)) > circle.Radius + grow || points.Contains((x, y))));
            var query = PreparedShapeQuery.Prepare(new XYShapeQuery("field", SpatialRelation.Contains, circle));
            bool actual = query.WithinRelation(ShapeTessellator.PrepareXY(geometry, 0)) == SpatialWithinRelation.Candidate;
            string text = $"Round {round}, circle ({circle.X},{circle.Y}) {circle.Radius}, value {string.Join(" + ", shapes.Select(static shape => shape.Text))}";
            if (!Holds(0))
            {
                Assert.False(actual, $"Contains should be False. {text}");
                refused++;
            }
            else if (circle.Radius == 0 || Holds(0.57))
            {
                Assert.True(actual, $"Contains should be True. {text}");
                held++;
            }
        }

        Assert.True(held > 100 && refused > 100, $"{held} held, {refused} refused.");
    }

    [Fact(DisplayName = "Spatial relations: A box on the globe holds a circle when it holds its edge")]
    public void GlobeBoxes_HoldCircles()
    {
        var random = new Random(8); // NOSONAR: S2245, repeatable test shapes.
        int held = 0, refused = 0;
        for (int round = 0; round < 4000; round++)
        {
            bool everyLongitude = random.Next(8) == 0;
            int west = everyLongitude ? -180 : random.Next(-180, 180), south = random.Next(-90, 70), width = everyLongitude ? 360 : random.Next(1, 355);
            int height = random.Next(3) == 0 ? 90 - south : random.Next(1, 90 - south + 1);
            var box = new GeoRectangle(south, west, south + height, west + width > 180 ? west + width - 360 : west + width);
            var circle = new GeoCircle(random.Next(-85, 86), random.Next(-180, 181), random.Next(1, 60) * 50_000d);
            bool Holds(double scale) => Enumerable.Range(0, 361).All(bearing =>
            {
                double angle = circle.RadiusMetres * scale / 6_371_000d, turn = bearing * Math.PI / 180, start = circle.Latitude * Math.PI / 180;
                double sine = Math.Sin(start) * Math.Cos(angle) + Math.Cos(start) * Math.Sin(angle) * Math.Cos(turn);
                double latitude = Math.Asin(sine) * 180 / Math.PI;
                double longitude = circle.Longitude + Math.Atan2(Math.Sin(turn) * Math.Sin(angle) * Math.Cos(start), Math.Cos(angle) - Math.Sin(start) * sine) * 180 / Math.PI;
                double fromWest = ((longitude - west) % 360 + 360) % 360;
                return latitude >= south && latitude <= south + height && fromWest <= width;
            }) && ((circle.Longitude - west) % 360 + 360) % 360 <= width && circle.Latitude >= south && circle.Latitude <= south + height
                && (south + height == 90 && everyLongitude || circle.Latitude + circle.RadiusMetres * scale / 6_371_000d * 180 / Math.PI < 90)
                && (south == -90 && everyLongitude || circle.Latitude - circle.RadiusMetres * scale / 6_371_000d * 180 / Math.PI > -90);
            var query = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Contains, circle));
            bool actual = query.WithinRelation(ShapeTessellator.PrepareGeo(box, 0)) == SpatialWithinRelation.Candidate;
            string text = $"Round {round}, circle ({circle.Latitude},{circle.Longitude}) {circle.RadiusMetres}, box S{south} W{west} N{south + height} width {width}";
            if (!Holds(0.99))
            {
                Assert.False(actual, $"Contains should be False. {text}");
                refused++;
            }
            else if (Holds(1.01))
            {
                Assert.True(actual, $"Contains should be True. {text}");
                held++;
            }
        }

        Assert.True(held > 100 && refused > 100, $"{held} held, {refused} refused.");
    }

    [Fact(DisplayName = "A circle can cover both ends of a meridian and miss the equator")]
    public void GlobeCircle_MissesEquatorBetweenCoveredVertices()
    {
        var circle = new GeoCircle(0, 0, 123.5 * Math.PI / 180 * 6_371_000);
        var query = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Within, circle));
        var polygon = new GeoPolygon(
        [
            new GeoPoint(-18, 123.75), new GeoPoint(54, 123.75), new GeoPoint(54, 101.25),
        ]);

        // The eastern side crosses the equator a quarter of the way up, 123.75 degrees from the centre.
        Assert.False(query.Covers(Assert.Single(ShapeTessellator.PrepareGeo(polygon, 0))));
    }

    [Theory(DisplayName = "Spatial relations: A small hole between three circles on the globe is noticed")]
    [InlineData(0.05, false)]
    [InlineData(-0.05, true)]
    public void SmallHoleBetweenCircles_IsNoticed(double gap, bool covered)
    {
        // Two circles of ten degrees cross above the equator, and the third stops short of that crossing or reaches past it.
        const double Degree = Math.PI / 180, Radius = 10 * Degree;
        double crossing = Math.Acos(Math.Cos(Radius) / Math.Cos(5 * Degree)), away = Radius + gap * Degree, bearing = 20 * Degree;
        double latitude = Math.Asin(Math.Sin(crossing) * Math.Cos(away) + Math.Cos(crossing) * Math.Sin(away) * Math.Cos(bearing));
        double longitude = Math.Atan2(Math.Sin(bearing) * Math.Sin(away) * Math.Cos(crossing), Math.Cos(away) - Math.Sin(crossing) * Math.Sin(latitude));
        GeoCircle[] circles = [new(0, -5, Radius * 6_371_000), new(0, 5, Radius * 6_371_000), new(latitude / Degree, longitude / Degree, Radius * 6_371_000)];
        var query = PreparedShapeQuery.Prepare(new GeoShapeQuery("field", SpatialRelation.Within, new GeoGeometryCollection([.. circles])));
        Assert.Equal(covered, ShapeTessellator.PrepareGeo(new GeoRectangle(8, -1, 9.5, 1), 0).All(query.Covers));
    }

    /// <summary>
    /// A grid cannot settle a relation that depends on less than its spacing, so an answer is required only when it stays the
    /// same with every circle smaller and larger by that spacing.
    /// </summary>
    private static void CompareCircles(PreparedShapeQuery query, List<ShapePrimitive> value, HashSet<(int, int)> points, Func<(int, int), double, bool> held, double gap, Dictionary<(string, bool), int> outcomes, string text)
    {
        if (points.Any(point => held(point, 0)))
            Require("Intersects", true, value.Any(query.Intersects));
        else if (!points.Any(point => held(point, gap)))
            Require("Intersects", false, value.Any(query.Intersects));
        if (points.Any(point => !held(point, 0)))
            Require("Within", false, value.All(query.Covers));
        else if (points.All(point => held(point, -gap)))
            Require("Within", true, value.All(query.Covers));

        void Require(string relation, bool expected, bool actual)
        {
            Assert.True(expected == actual, $"{relation} should be {expected}. {text}");
            outcomes[(relation, expected)] = outcomes.GetValueOrDefault((relation, expected)) + 1;
        }
    }

    private static void RequireOutcomes(Dictionary<(string, bool), int> outcomes)
    {
        Assert.Equal(4, outcomes.Count);
        Assert.All(outcomes, static pair => Assert.True(pair.Value > 40, $"{pair.Key} was seen {pair.Value} times."));
    }

    #endregion

    private static void Compare(PreparedShapeQuery query, List<ShapePrimitive> value, HashSet<(int, int)> valuePoints, HashSet<(int, int)> queryPoints, Dictionary<(SpatialRelation, bool), int> seen, string text)
    {
        Require(SpatialRelation.Intersects, valuePoints.Overlaps(queryPoints), value.Any(query.Intersects));
        Require(SpatialRelation.Within, valuePoints.IsSubsetOf(queryPoints), value.All(query.Covers));
        Require(SpatialRelation.Contains, queryPoints.IsSubsetOf(valuePoints), query.WithinRelation(value) == SpatialWithinRelation.Candidate);

        void Require(SpatialRelation relation, bool expected, bool actual)
        {
            Assert.True(expected == actual, $"{relation} should be {expected}. {text}");
            seen[(relation, expected)] = seen.GetValueOrDefault((relation, expected)) + 1;
        }
    }
}

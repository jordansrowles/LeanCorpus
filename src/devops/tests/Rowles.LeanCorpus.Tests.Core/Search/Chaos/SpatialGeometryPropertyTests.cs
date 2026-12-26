using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Search.Spatial;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Chaos)]
[Area(TestArea.Search)]
[Technique(TestTechnique.PropertyBased)]
public sealed class SpatialGeometryPropertyTests
{
    [Property(DisplayName = "Geo sortable encoding is monotonic", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void GeoEncoding_IsMonotonic(NonEmptyArray<int> input)
    {
        int previous = int.MinValue;
        foreach (double latitude in input.Get.Select(static value => Coordinate(value, 90)).Order())
        {
            int encoded = GeoEncodingUtils.EncodeLatFloor(latitude);
            Assert.True(encoded >= previous);
            Assert.InRange(encoded, GeoEncodingUtils.EncodeLatFloor(Math.BitDecrement(latitude)), GeoEncodingUtils.EncodeLatFloor(Math.BitIncrement(latitude)));
            previous = encoded;
        }
    }

    [Property(DisplayName = "XY sortable encoding round-trips generated finite values", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void XYEncoding_RoundTripsFiniteValues(NonEmptyArray<int> input)
    {
        Span<byte> encoded = stackalloc byte[4];
        foreach (int value in input.Get)
        {
            float coordinate = BitConverter.Int32BitsToSingle(Scatter(value));
            if (!float.IsFinite(coordinate))
                continue;
            XYEncodingUtils.Encode(coordinate, encoded);
            Assert.Equal(coordinate, XYEncodingUtils.Decode(encoded));
        }
    }

    [Property(DisplayName = "Equivalent ring closure and winding canonicalise identically", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void GeoPolygon_CanonicalisationIsDeterministic(NonEmptyArray<byte> input)
    {
        byte[] values = input.Get;
        double width = 1 + values[0] % 20;
        double height = 1 + values[^1] % 20;
        var counterClockwise = new[]
        {
            new GeoPoint(0, 0),
            new GeoPoint(0, width),
            new GeoPoint(height, width),
            new GeoPoint(height, 0),
        };
        var clockwiseWithClosure = counterClockwise.Reverse().Append(counterClockwise[^1]);

        var first = new GeoPolygon(counterClockwise);
        var second = new GeoPolygon(clockwiseWithClosure);
        Assert.Equal(first, second);
        Assert.Equal([.. counterClockwise, counterClockwise[0]], first.Shell);

        Assert.Equal(first, new GeoPolygon(first.Shell));
    }

    [Property(DisplayName = "Geo floor and ceiling bounds contain generated coordinates", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void GeoEncoding_FloorAndCeilingContainValues(NonEmptyArray<int> input)
    {
        foreach (int value in input.Get)
        {
            double latitude = Coordinate(value, 90);
            double longitude = Coordinate(value, 180);

            // The floor is the last step that is not above the coordinate, and the ceiling the first that is not below it.
            int floor = GeoEncodingUtils.EncodeLatFloor(latitude);
            Assert.True(GeoEncodingUtils.DecodeLat(floor) <= latitude && GeoEncodingUtils.DecodeLat(floor + 1) > latitude);
            int ceiling = GeoEncodingUtils.EncodeLatCeil(latitude);
            Assert.True(GeoEncodingUtils.DecodeLat(ceiling) >= latitude && GeoEncodingUtils.DecodeLat(ceiling - 1) < latitude);
            floor = GeoEncodingUtils.EncodeLonFloor(longitude);
            Assert.True(GeoEncodingUtils.DecodeLon(floor) <= longitude && GeoEncodingUtils.DecodeLon(floor + 1) > longitude);
            ceiling = GeoEncodingUtils.EncodeLonCeil(longitude);
            Assert.True(GeoEncodingUtils.DecodeLon(ceiling) >= longitude && GeoEncodingUtils.DecodeLon(ceiling - 1) < longitude);
        }
    }

    [Property(DisplayName = "Generated invalid polygon topology fails boundedly", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void GeoPolygon_InvalidBowTieIsRejected(NonEmptyArray<byte> input)
    {
        double width = 1 + input.Get[0] % 100;
        double height = 1 + input.Get[^1] % 40;

        // The two halves differ in size, so the area is not zero and only the crossing makes it invalid.
        var error = Assert.Throws<ArgumentException>(() => new GeoPolygon([
            new GeoPoint(0, 0),
            new GeoPoint(height, width),
            new GeoPoint(0, width),
            new GeoPoint(height / 2, 0)]));
        Assert.Contains("must not self-intersect", error.Message, StringComparison.Ordinal);

        // The same corners in order round the edge are valid.
        _ = new GeoPolygon([
            new GeoPoint(0, 0),
            new GeoPoint(0, width),
            new GeoPoint(height, width),
            new GeoPoint(height / 2, 0)]);
    }

    [Property(DisplayName = "Generated dateline polygons canonicalise deterministically", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void GeoPolygon_DatelineCanonicalisationIsDeterministic(NonEmptyArray<byte> input)
    {
        double south = -50 + input.Get[0] % 20;
        double north = south + 20 + input.Get[^1] % 20;
        var points = new[]
        {
            new GeoPoint(south + 10, 179),
            new GeoPoint(north, -179),
            new GeoPoint(south, -179),
        };

        var first = new GeoPolygon(points);
        var second = new GeoPolygon(first.Shell);
        Assert.Equal(first, second);
        Assert.Contains(first.Shell, point => point.Longitude == 180);
        Assert.Contains(first.Shell, point => point.Longitude == -180);
        // Both sides cross the line half way.
        double[] crossings = [(south + 10 + south) / 2, (south + 10 + north) / 2];
        foreach (double side in new[] { -180.0, 180.0 })
            Assert.Equal(crossings, first.Shell.Where(point => Math.Abs(point.Longitude - side) < 1e-9).Select(static point => Math.Round(point.Latitude, 9)).Distinct().Order());
    }

    [Property(DisplayName = "Generated XY simplification returns valid deterministic lines and polygons", MaxTest = 200, StartSize = 1, EndSize = 128)]
    public void XYSimplification_ReturnedLinesAndPolygonsAreValidAndDeterministic(NonEmptyArray<byte> input)
    {
        byte[] values = input.Get;
        var linePoints = new XYPoint[values.Length + 2];
        linePoints[0] = new XYPoint(0, 0);
        for (int i = 0; i < values.Length; i++)
        {
            float offset = ((values[i] / 255f) - 0.5f) * 0.05f;
            linePoints[i + 1] = new XYPoint(i + 1, offset);
        }
        linePoints[^1] = new XYPoint(values.Length + 1, 0);

        var line = new XYLineString(linePoints);
        XYLineString simplifiedLine = XYSimplifier.Simplify(line, 0.1f);
        XYLineString repeatedLine = XYSimplifier.Simplify(line, 0.1f);
        Assert.Equal(line.Points[0], simplifiedLine.Points[0]);
        Assert.Equal(line.Points[^1], simplifiedLine.Points[^1]);
        Assert.Equal(simplifiedLine, repeatedLine);
        _ = new XYLineString(simplifiedLine.Points);

        float Offset(int index) => ((values[index % values.Length] / 255f) - 0.5f) * 0.1f;
        var polygon = new XYPolygon(
        [
            new XYPoint(0, 0),
            new XYPoint(5, Offset(0)),
            new XYPoint(10, 0),
            new XYPoint(10 + Offset(1), 5),
            new XYPoint(10, 10),
            new XYPoint(5, 10 + Offset(2)),
            new XYPoint(0, 10),
            new XYPoint(Offset(3), 5),
        ]);

        XYPolygon simplifiedPolygon = XYSimplifier.Simplify(polygon, 0.1f);
        XYPolygon repeatedPolygon = XYSimplifier.Simplify(polygon, 0.1f);
        Assert.Equal(simplifiedPolygon, repeatedPolygon);
        _ = new XYPolygon(simplifiedPolygon.Shell, simplifiedPolygon.Holes);
        // Everything between the corners is nearer to the straight line than the tolerance.
        Assert.Equal([line.Points[0], line.Points[^1]], simplifiedLine.Points);
        Assert.Equal([new XYPoint(0, 0), new XYPoint(0, 10), new XYPoint(10, 0), new XYPoint(10, 10)],
            simplifiedPolygon.Shell.Distinct().OrderBy(static point => point.X).ThenBy(static point => point.Y));

        // A point that is further away stays.
        linePoints[1] = new XYPoint(1, 5);
        Assert.Contains(linePoints[1], XYSimplifier.Simplify(new XYLineString(linePoints), 0.1f).Points);
    }

    /// <summary>Spreads small generated numbers over all numbers.</summary>
    private static int Scatter(int value) => unchecked((int)((uint)value * 2654435761u + 12345u));

    /// <summary>A coordinate that is strictly inside the limits and between two steps of the encoding.</summary>
    private static double Coordinate(int value, double limit)
        => (Scatter(value) + 0.3 + (Math.Abs(value % 5) / 10.0)) / 2147483649.0 * limit;
}

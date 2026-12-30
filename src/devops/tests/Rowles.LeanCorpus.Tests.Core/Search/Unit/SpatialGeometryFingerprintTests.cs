using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// The text that stands for a shape in the key of a cached query. Two shapes with the same text would get each
/// other's results.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class SpatialGeometryFingerprintTests
{
    [Fact(DisplayName = "Shape fingerprint: Different shapes on a map have different text, and equal ones the same")]
    public void GeoShapes_AreToldApart() => CheckAll(static () =>
    [
        Geo(new GeoPoint(1, 2)), Geo(new GeoPoint(2, 1)), Geo(new GeoPoint(1, 2.0000000000000004)), Geo(new GeoPoint(-1, 2)), Geo(new GeoPoint(12, 1)), Geo(new GeoPoint(1, 21)),
        Geo(new GeoRectangle(1, 2, 3, 4)), Geo(new GeoRectangle(1, 2, 3, 5)), Geo(new GeoRectangle(1, 2, 4, 4)), Geo(new GeoRectangle(1, 3, 3, 4)), Geo(new GeoRectangle(0, 2, 3, 4)),
        Geo(new GeoCircle(1, 2, 3)), Geo(new GeoCircle(1, 2, 4)), Geo(new GeoCircle(1, 3, 3)), Geo(new GeoCircle(2, 2, 3)), Geo(new GeoCircle(1, 2, 0)),
        Geo(new GeoLineString(Points((0, 0), (5, 5)))), Geo(new GeoLineString(Points((0, 0), (5, 6)))), Geo(new GeoLineString(Points((0, 0), (5, 5), (9, 1)))),
        Geo(new GeoPolygon(Square(0, 0, 10))), Geo(new GeoPolygon(Square(0, 0, 11))),
        Geo(new GeoPolygon(Square(0, 0, 10), [Square(1, 1, 2)])), Geo(new GeoPolygon(Square(0, 0, 10), [Square(1, 1, 3)])),
        Geo(new GeoPolygon(Square(0, 0, 10), [Square(1, 1, 2), Square(5, 5, 2)])),
        Geo(new GeoGeometryCollection([new GeoPoint(1, 2)])), Geo(new GeoGeometryCollection([new GeoPoint(1, 2), new GeoPoint(3, 4)])),
        Geo(new GeoGeometryCollection([new GeoPoint(1, 2), new GeoCircle(3, 4, 5)])),
        Geo(new GeoGeometryCollection([new GeoPolygon(Square(0, 0, 10)), new GeoLineString(Points((0, 0), (5, 5)))])),
    ]);

    [Fact(DisplayName = "Shape fingerprint: Different shapes on a plane have different text, and equal ones the same")]
    public void FlatShapes_AreToldApart() => CheckAll(static () =>
    [
        Flat(new XYPoint(1, 2)), Flat(new XYPoint(2, 1)), Flat(new XYPoint(MathF.BitIncrement(1), 2)), Flat(new XYPoint(12, 1)), Flat(new XYPoint(1, 21)), Flat(new XYPoint(float.MaxValue, float.MinValue)),
        Flat(new XYRectangle(1, 2, 3, 4)), Flat(new XYRectangle(1, 2, 3, 5)), Flat(new XYRectangle(1, 2, 4, 4)), Flat(new XYRectangle(1, 3, 3, 4)), Flat(new XYRectangle(0, 2, 3, 4)),
        Flat(new XYCircle(1, 2, 3)), Flat(new XYCircle(1, 2, 4)), Flat(new XYCircle(1, 3, 3)), Flat(new XYCircle(2, 2, 3)),
        Flat(new XYLineString(Flats((0, 0), (5, 5)))), Flat(new XYLineString(Flats((0, 0), (5, 6)))), Flat(new XYLineString(Flats((0, 0), (5, 5), (9, 1)))),
        Flat(new XYPolygon(Block(0, 0, 10))), Flat(new XYPolygon(Block(0, 0, 11))),
        Flat(new XYPolygon(Block(0, 0, 10), [Block(1, 1, 2)])), Flat(new XYPolygon(Block(0, 0, 10), [Block(1, 1, 3)])),
        Flat(new XYPolygon(Block(0, 0, 10), [Block(1, 1, 2), Block(5, 5, 2)])),
        Flat(new XYGeometryCollection([new XYPoint(1, 2)])), Flat(new XYGeometryCollection([new XYPoint(1, 2), new XYPoint(3, 4)])),
        Flat(new XYGeometryCollection([new XYPoint(1, 2), new XYCircle(3, 4, 5)])),
        Flat(new XYGeometryCollection([new XYPolygon(Block(0, 0, 10)), new XYLineString(Flats((0, 0), (5, 5)))])),
    ]);

    [Fact(DisplayName = "Shape fingerprint: Zero and minus zero are the same place")]
    public void MinusZero_IsZero()
    {
        Assert.Equal(Geo(new GeoPoint(0, 0)), Geo(new GeoPoint(-0.0, -0.0)));
        Assert.Equal(Geo(new GeoCircle(0, 0, 0)), Geo(new GeoCircle(-0.0, -0.0, -0.0)));
        Assert.Equal(Flat(new XYPoint(0, 0)), Flat(new XYPoint(-0f, -0f)));
        Assert.Equal(Flat(new XYCircle(0, 0, 1)), Flat(new XYCircle(-0f, -0f, 1)));
    }

    [Fact(DisplayName = "Shape fingerprint: The text does not depend on the language of the computer")]
    public void Culture_ChangesNothing()
    {
        string geo = Geo(new GeoPoint(-1.5, 2.25)), flat = Flat(new XYPoint(-1.5f, 2.25f));
        var before = CultureInfo.CurrentCulture;
        try
        {
            var other = (CultureInfo)CultureInfo.GetCultureInfo("cy-GB").Clone();
            other.NumberFormat.NumberDecimalSeparator = ",";
            other.NumberFormat.NegativeSign = "~";
            CultureInfo.CurrentCulture = other;
            Assert.Equal(geo, Geo(new GeoPoint(-1.5, 2.25)));
            Assert.Equal(flat, Flat(new XYPoint(-1.5f, 2.25f)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private static void CheckAll(Func<string[]> create)
    {
        string[] shapes = create();
        Assert.Equal(shapes, create());
        Assert.Equal(shapes.Length, shapes.Distinct(StringComparer.Ordinal).Count());
    }

    private static string Geo(IGeoGeometry geometry)
    {
        var text = new StringBuilder();
        SpatialGeometryFingerprint.Append(geometry, text);
        return text.ToString();
    }

    private static string Flat(IXYGeometry geometry)
    {
        var text = new StringBuilder();
        SpatialGeometryFingerprint.Append(geometry, text);
        return text.ToString();
    }

    private static GeoPoint[] Points(params (double Latitude, double Longitude)[] points) => [.. points.Select(static point => new GeoPoint(point.Latitude, point.Longitude))];

    private static GeoPoint[] Square(double south, double west, double size)
        => Points((south, west), (south, west + size), (south + size, west + size), (south + size, west), (south, west));

    private static XYPoint[] Flats(params (float X, float Y)[] points) => [.. points.Select(static point => new XYPoint(point.X, point.Y))];

    private static XYPoint[] Block(float x, float y, float size) => Flats((x, y), (x + size, y), (x + size, y + size), (x, y + size), (x, y));
}

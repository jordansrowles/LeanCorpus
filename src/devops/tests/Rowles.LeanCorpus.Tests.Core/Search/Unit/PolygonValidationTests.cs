using System.Diagnostics;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Compares the check of a polygon's sides with one that looks at every pair of sides in whole numbers.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class PolygonValidationTests
{
    [Theory(DisplayName = "Polygon validation: A ring is refused exactly when two of its sides meet")]
    [InlineData(1, 5)]
    [InlineData(2, 9)]
    [InlineData(3, 40)]
    public void Ring_IsRefused_WhenSidesMeet(int seed, int size)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test shapes.
        int refused = 0, accepted = 0;
        for (int round = 0; round < 6000; round++)
        {
            (int X, int Y)[] ring = NextRing(random, size, 0, 0);
            bool valid = IsValid(ring);
            Assert.True(valid == IsAccepted(() => new XYPolygon(Flat(ring))), $"flat, round {round}: {string.Join(' ', ring)}");
            Assert.True(valid == IsAccepted(() => new GeoPolygon(Round(ring))), $"round, round {round}: {string.Join(' ', ring)}");
            _ = valid ? accepted++ : refused++;
        }

        Assert.True(refused > 200 && accepted > 200, $"{refused} refused, {accepted} accepted");
    }

    [Theory(DisplayName = "Polygon validation: Holes are refused exactly when they meet something or are outside")]
    [InlineData(1)]
    [InlineData(2)]
    public void Holes_AreRefused_WhenTheyMeetSomething(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test shapes.
        int refused = 0, accepted = 0;
        for (int round = 0; round < 4000; round++)
        {
            // An L, so that a hole can be outside it and still inside the box around it.
            (int X, int Y)[] shell = [(0, 0), (40, 0), (40, 20), (20, 20), (20, 40), (0, 40)];
            (int X, int Y)[][] holes = [.. Enumerable.Range(0, random.Next(1, 7)).Select(_ => NextBox(random, 40))];
            bool valid = holes.All(hole => Contains(shell, hole[0]) && !Meet(shell, hole))
                && !holes.Index().Any(first => holes.Take(first.Index).Any(second =>
                    Meet(first.Item, second) || Contains(first.Item, second[0]) || Contains(second, first.Item[0])));
            Assert.True(valid == IsAccepted(() => new XYPolygon(Flat(shell), holes.Select(Flat))), $"flat, round {round}: {string.Join(" | ", holes.Select(static hole => string.Join(' ', hole)))}");
            Assert.True(valid == IsAccepted(() => new GeoPolygon(Round(shell), holes.Select(Round))), $"round, round {round}: {string.Join(" | ", holes.Select(static hole => string.Join(' ', hole)))}");
            _ = valid ? accepted++ : refused++;
        }

        Assert.True(refused > 200 && accepted > 200, $"{refused} refused, {accepted} accepted");
    }

    [Fact(DisplayName = "Polygon validation: Two hundred thousand corners or fifty thousand holes do not take minutes")]
    public void LargePolygon_IsCheckedQuickly()
    {
        const int Side = 50_000;
        XYPoint[] square =
        [
            .. Enumerable.Range(0, Side).Select(static i => new XYPoint(i, 0)), .. Enumerable.Range(0, Side).Select(static i => new XYPoint(Side, i)),
            .. Enumerable.Range(0, Side).Select(static i => new XYPoint(Side - i, Side)), .. Enumerable.Range(0, Side).Select(static i => new XYPoint(0, Side - i)),
        ];
        // Every pair of sides, or of holes, would be billions of comparisons.
        var time = Stopwatch.StartNew();
        Assert.Equal(4 * Side + 1, new XYPolygon(square).Shell.Count);
        var holes = Enumerable.Range(0, Side).Select(static i => Flat(Box(2 + i % 250 * 4, 2 + i / 250 * 4, 2)));
        Assert.Equal(Side, new XYPolygon([new XYPoint(0, 0), new XYPoint(2000, 0), new XYPoint(2000, 2000), new XYPoint(0, 2000)], holes).Holes.Count);
        GeoPoint[] ring = [.. Enumerable.Range(0, 100_000).Select(static i => Math.SinCos(i * Math.Tau / 100_000)).Select(static at => new GeoPoint(at.Sin * 60, at.Cos * 60))];
        Assert.True(new GeoPolygon(ring).Shell.Count > 100_000);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(30), $"{time.Elapsed}");
    }

    #region The reference

    private static (int X, int Y)[] NextRing(Random random, int size, int left, int top)
    {
        while (true)
        {
            // Corners in order around a centre give a good number of rings that are valid.
            var corners = Enumerable.Range(0, random.Next(3, 11)).Select(_ => (X: left + random.Next(size), Y: top + random.Next(size))).Distinct().ToArray();
            if (random.Next(3) != 0)
                corners = [.. corners.OrderBy(corner => Math.Atan2(corner.Y - top - size / 2.0, corner.X - left - size / 2.0))];
            if (corners.Length >= 3)
                return corners;
        }
    }

    private static (int X, int Y)[] NextBox(Random random, int size) => Box(random.Next(size), random.Next(size), random.Next(1, 12));

    private static (int X, int Y)[] Box(int x, int y, int size) => [(x, y), (x + size, y), (x + size, y + size), (x, y + size)];

    private static bool IsValid((int X, int Y)[] ring)
    {
        long area = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            var (a, b) = (ring[i], ring[(i + 1) % ring.Length]);
            area += (long)a.X * b.Y - (long)b.X * a.Y;
            for (int j = 0; j < ring.Length; j++)
            {
                if (j != i && (i + 1) % ring.Length != j && (j + 1) % ring.Length != i && Meet(a, b, ring[j], ring[(j + 1) % ring.Length]))
                    return false;
            }
        }

        return area != 0;
    }

    private static bool Meet((int X, int Y)[] first, (int X, int Y)[] second)
        => first.Index().Any(a => second.Index().Any(b => Meet(a.Item, first[(a.Index + 1) % first.Length], b.Item, second[(b.Index + 1) % second.Length])));

    private static bool Meet((int X, int Y) a, (int X, int Y) b, (int X, int Y) c, (int X, int Y) d)
    {
        if (On(a, b, c) || On(a, b, d) || On(c, d, a) || On(c, d, b))
            return true;
        return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
    }

    private static bool On((int X, int Y) a, (int X, int Y) b, (int X, int Y) point)
        => Side(a, b, point) == 0 && point.X >= Math.Min(a.X, b.X) && point.X <= Math.Max(a.X, b.X) && point.Y >= Math.Min(a.Y, b.Y) && point.Y <= Math.Max(a.Y, b.Y);

    private static int Side((int X, int Y) a, (int X, int Y) b, (int X, int Y) c)
        => Math.Sign((long)(b.X - a.X) * (c.Y - a.Y) - (long)(b.Y - a.Y) * (c.X - a.X));

    private static bool Contains((int X, int Y)[] ring, (int X, int Y) point)
    {
        if (ring.Index().Any(a => On(a.Item, ring[(a.Index + 1) % ring.Length], point)))
            return true;
        int turns = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            var (a, b) = (ring[i], ring[(i + 1) % ring.Length]);
            if (a.Y <= point.Y && b.Y > point.Y && Side(a, b, point) > 0)
                turns++;
            else if (a.Y > point.Y && b.Y <= point.Y && Side(a, b, point) < 0)
                turns--;
        }

        return turns != 0;
    }

    private static bool IsAccepted(Func<object> create)
    {
        try
        {
            create();
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static XYPoint[] Flat((int X, int Y)[] ring) => [.. ring.Select(static at => new XYPoint(at.X, at.Y))];

    private static GeoPoint[] Round((int X, int Y)[] ring) => [.. ring.Select(static at => new GeoPoint(at.Y, at.X))];

    #endregion
}

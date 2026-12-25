namespace Rowles.LeanCorpus.Search.Geo.Internal;

/// <summary>Bounds that narrow a search for a circle before distances are measured.</summary>
internal static class GeoCircleBounds
{
    private const double EarthRadiusMetres = 6_371_000.0;

    // Without some room, rounding can leave out a point that lies exactly on the circle. A billionth of a degree is a
    // tenth of a millimetre. Near a pole the error in the sine is divided by a small cosine, so the sine needs room of
    // its own. Forty million circles needed at most 3e-16.
    private const double Room = 1e-9;
    private const double SineRoom = 1e-14;

    /// <summary>
    /// Returns how many degrees of latitude and longitude a circle can reach from its centre: slightly too many, never
    /// too few. The longitude is 180 when the circle may hold a pole.
    /// </summary>
    internal static (double Latitude, double Longitude) Reach(double latitude, double radiusMetres)
    {
        // Distances to nearly the opposite side of the world are too imprecise to bound.
        double angle = radiusMetres / EarthRadiusMetres;
        if (angle >= 3.14)
            return (180, 180);

        double reach = double.RadiansToDegrees(angle) + Room;
        if (Math.Abs(latitude) + reach >= 90)
            return (reach, 180);

        double ratio = (Math.Sin(angle) + SineRoom) / Math.Cos(double.DegreesToRadians(latitude));
        return (reach, double.RadiansToDegrees(Math.Asin(Math.Min(ratio, 1))) + Room);
    }
}

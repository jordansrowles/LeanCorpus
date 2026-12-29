using System.Buffers.Binary;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Searcher.Internal;
using Rowles.LeanCorpus.Search.XY;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Core.Search.Sorting;

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class SpatialDistanceLowerBoundTests
{
    [Fact]
    public void GeoCellLowerBoundNeverExceedsSampledHaversineDistance()
    {
        var random = new Random(0x7015);
        for (int iteration = 0; iteration < 1_000; iteration++)
        {
            double firstLatitude = random.NextDouble() * 180 - 90;
            double secondLatitude = random.NextDouble() * 180 - 90;
            double minimumLatitude = Math.Min(firstLatitude, secondLatitude);
            double maximumLatitude = Math.Max(firstLatitude, secondLatitude);
            double firstLongitude = random.NextDouble() * 360 - 180;
            double secondLongitude = random.NextDouble() * 360 - 180;
            double minimumLongitude = Math.Min(firstLongitude, secondLongitude);
            double maximumLongitude = Math.Max(firstLongitude, secondLongitude);
            double originLatitude = random.NextDouble() * 180 - 90;
            double originLongitude = random.NextDouble() * 360 - 180;
            uint minLonCode = EncodeGeo(GeoEncodingUtils.EncodeLon(minimumLongitude));
            uint maxLonCode = EncodeGeo(GeoEncodingUtils.EncodeLon(maximumLongitude));
            uint minLatCode = EncodeGeo(GeoEncodingUtils.EncodeLat(minimumLatitude));
            uint maxLatCode = EncodeGeo(GeoEncodingUtils.EncodeLat(maximumLatitude));

            double lowerBound = SpatialDistanceLowerBound.GeoMetres(
                originLatitude, originLongitude, minLonCode, maxLonCode, minLatCode, maxLatCode);
            // Random points, and the point of the cell with the nearest coordinates, which is the origin itself inside the cell.
            for (int sample = 0; sample <= 8; sample++)
            {
                double latitude = sample == 8 ? Math.Clamp(originLatitude, minimumLatitude, maximumLatitude)
                    : minimumLatitude + random.NextDouble() * (maximumLatitude - minimumLatitude);
                double longitude = sample == 8 ? Math.Clamp(originLongitude, minimumLongitude, maximumLongitude)
                    : minimumLongitude + random.NextDouble() * (maximumLongitude - minimumLongitude);
                double actual = GeoEncodingUtils.HaversineDistance(originLatitude, originLongitude, latitude, longitude);
                Assert.True(lowerBound <= actual,
                    $"Lower bound {lowerBound:R} exceeded sampled distance {actual:R}; origin=({originLatitude:R},{originLongitude:R}), cell=({minimumLatitude:R}..{maximumLatitude:R},{minimumLongitude:R}..{maximumLongitude:R}), sample=({latitude:R},{longitude:R}).");
            }
        }

        AssertGeoCellBound(new GeoPoint(89.999, 179.999), -180, -179.99, 89.9, 90);
        AssertGeoCellBound(new GeoPoint(-89.999, -179.999), 179.99, 180, -90, -89.9);
    }

    [Fact]
    public void GeoCellLowerBoundHoldsForTinyCellsNearTheOriginAndTheOppositeSide()
    {
        var random = new Random(0x7017); // NOSONAR: S2245, repeatable test data, not security.
        for (int iteration = 0; iteration < 200_000; iteration++)
        {
            double originLatitude = random.Next(4) switch { 0 => 90 - Math.Pow(10, -random.NextDouble() * 8), 1 => 0, _ => random.NextDouble() * 178 - 89 };
            double originLongitude = random.NextDouble() * 340 - 170;
            bool opposite = iteration % 2 == 1;
            double size = Math.Pow(10, -3 - random.NextDouble() * 6);
            double latitude = Math.Clamp((opposite ? -originLatitude : originLatitude) + (random.NextDouble() * 2 - 1) * size, -90, 90 - size);
            double longitude = Math.Clamp((opposite ? originLongitude - Math.CopySign(180, originLongitude) : originLongitude) + (random.NextDouble() * 2 - 1) * size, -180, 180 - size);
            double farLatitude = latitude + random.NextDouble() * size, farLongitude = longitude + random.NextDouble() * size;

            double lowerBound = SpatialDistanceLowerBound.GeoMetres(
                originLatitude, originLongitude,
                EncodeGeo(GeoEncodingUtils.EncodeLon(longitude)), EncodeGeo(GeoEncodingUtils.EncodeLon(farLongitude)),
                EncodeGeo(GeoEncodingUtils.EncodeLat(latitude)), EncodeGeo(GeoEncodingUtils.EncodeLat(farLatitude)));
            double actual = Math.Min(
                GeoEncodingUtils.HaversineDistance(originLatitude, originLongitude, latitude, longitude),
                GeoEncodingUtils.HaversineDistance(originLatitude, originLongitude, farLatitude, farLongitude));
            Assert.True(lowerBound <= actual,
                $"Lower bound {lowerBound:R} exceeded distance {actual:R}; origin=({originLatitude:R},{originLongitude:R}), cell=({latitude:R}..{farLatitude:R},{longitude:R}..{farLongitude:R}).");
        }
    }

    [Fact]
    public void XYCellLowerBoundNeverExceedsSampledSquaredDistance()
    {
        var random = new Random(0x7016);
        for (int iteration = 0; iteration < 1_000; iteration++)
        {
            float minimumX = (float)(random.NextDouble() * 2_000_000 - 1_000_000);
            float maximumX = minimumX + (float)(random.NextDouble() * 20_000);
            float minimumY = (float)(random.NextDouble() * 2_000_000 - 1_000_000);
            float maximumY = minimumY + (float)(random.NextDouble() * 20_000);
            float originX = (float)(random.NextDouble() * 2_000_000 - 1_000_000);
            float originY = (float)(random.NextDouble() * 2_000_000 - 1_000_000);
            uint minX = EncodeFloat(minimumX);
            uint maxX = EncodeFloat(maximumX);
            uint minY = EncodeFloat(minimumY);
            uint maxY = EncodeFloat(maximumY);

            // An origin inside the cell for a third of them, and always the nearest point of the cell among the samples.
            if (iteration % 3 == 0)
            {
                originX = minimumX + ((maximumX - minimumX) / 2);
                originY = minimumY + ((maximumY - minimumY) / 2);
            }

            double lowerBound = SpatialDistanceLowerBound.XYSquared(originX, originY, minX, maxX, minY, maxY);
            for (int sample = 0; sample <= 8; sample++)
            {
                float x = sample == 8 ? Math.Clamp(originX, minimumX, maximumX) : minimumX + (float)random.NextDouble() * (maximumX - minimumX);
                float y = sample == 8 ? Math.Clamp(originY, minimumY, maximumY) : minimumY + (float)random.NextDouble() * (maximumY - minimumY);
                double dx = (double)x - originX;
                double dy = (double)y - originY;
                Assert.True(lowerBound <= dx * dx + dy * dy);
            }
        }
    }

    private static void AssertGeoCellBound(
        GeoPoint origin,
        double minimumLongitude,
        double maximumLongitude,
        double minimumLatitude,
        double maximumLatitude)
    {
        double lowerBound = SpatialDistanceLowerBound.GeoMetres(
            origin.Latitude,
            origin.Longitude,
            EncodeGeo(GeoEncodingUtils.EncodeLon(minimumLongitude)),
            EncodeGeo(GeoEncodingUtils.EncodeLon(maximumLongitude)),
            EncodeGeo(GeoEncodingUtils.EncodeLat(minimumLatitude)),
            EncodeGeo(GeoEncodingUtils.EncodeLat(maximumLatitude)));
        for (int i = 0; i <= 10; i++)
        {
            double latitude = minimumLatitude + (maximumLatitude - minimumLatitude) * i / 10;
            for (int j = 0; j <= 10; j++)
            {
                double longitude = minimumLongitude + (maximumLongitude - minimumLongitude) * j / 10;
                double actual = GeoEncodingUtils.HaversineDistance(
                    origin.Latitude, origin.Longitude, latitude, longitude);
                Assert.True(lowerBound <= actual);
            }
        }
    }

    private static uint EncodeGeo(int value)
        => unchecked((uint)(value ^ int.MinValue));

    private static uint EncodeFloat(float value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        XYEncodingUtils.Encode(value, bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }
}

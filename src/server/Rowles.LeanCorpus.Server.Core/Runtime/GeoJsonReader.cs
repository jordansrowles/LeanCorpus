using System.Text.Json;
using Rowles.LeanCorpus.Search.Geo;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>
/// Reads GeoJSON geometry objects into engine geometries, within a point budget. Positions are <c>[lon, lat]</c>.
/// Besides the GeoJSON types, <c>Envelope</c> (<c>[[west, north], [east, south]]</c>) and <c>Circle</c>
/// (a centre position plus <c>radius</c> in metres) are accepted.
/// </summary>
internal static class GeoJsonReader
{
    private const int MaximumNesting = 8;

    internal static bool TryRead(JsonElement value, int maximumPoints, out IGeoGeometry? geometry, out string error)
    {
        geometry = null;
        int points = 0;
        try
        {
            geometry = Read(value, maximumPoints, ref points, depth: 0);
            error = string.Empty;
            return true;
        }
        catch (GeoJsonException exception)
        {
            error = exception.Message;
            return false;
        }
        catch (ArgumentException exception)
        {
            // Engine geometry constructors reject degenerate shapes, for example an unclosed or self-crossing ring.
            error = $"The shape is not a valid geometry: {exception.Message}";
            return false;
        }
    }

    private static IGeoGeometry Read(JsonElement value, int maximumPoints, ref int points, int depth)
    {
        if (depth > MaximumNesting)
            throw new GeoJsonException($"Geometry collections may nest at most {MaximumNesting} levels.");
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("type", out JsonElement typeElement) || typeElement.ValueKind != JsonValueKind.String)
            throw new GeoJsonException("A shape must be a GeoJSON geometry object with a \"type\".");

        string type = typeElement.GetString()!;
        if (type.Equals("GeometryCollection", StringComparison.OrdinalIgnoreCase))
        {
            if (!value.TryGetProperty("geometries", out JsonElement geometries) || geometries.ValueKind != JsonValueKind.Array || geometries.GetArrayLength() == 0)
                throw new GeoJsonException("A GeometryCollection requires a non-empty \"geometries\" array.");
            List<IGeoGeometry> parts = [];
            foreach (JsonElement part in geometries.EnumerateArray())
                parts.Add(Read(part, maximumPoints, ref points, depth + 1));
            return new GeoGeometryCollection(parts);
        }

        if (!value.TryGetProperty("coordinates", out JsonElement coordinates))
            throw new GeoJsonException($"A {type} requires \"coordinates\".");

        switch (type.ToLowerInvariant())
        {
            case "point":
                return Position(coordinates, maximumPoints, ref points);
            case "multipoint":
            {
                List<IGeoGeometry> positions = [];
                foreach (JsonElement position in Array(coordinates))
                    positions.Add(Position(position, maximumPoints, ref points));
                return Collection(positions);
            }
            case "linestring":
                return new GeoLineString(Positions(coordinates, maximumPoints, ref points, minimum: 2));
            case "multilinestring":
            {
                List<IGeoGeometry> lines = [];
                foreach (JsonElement line in Array(coordinates))
                    lines.Add(new GeoLineString(Positions(line, maximumPoints, ref points, minimum: 2)));
                return Collection(lines);
            }
            case "polygon":
                return Polygon(coordinates, maximumPoints, ref points);
            case "multipolygon":
            {
                List<IGeoGeometry> polygons = [];
                foreach (JsonElement polygon in Array(coordinates))
                    polygons.Add(Polygon(polygon, maximumPoints, ref points));
                return Collection(polygons);
            }
            case "envelope":
            {
                GeoPoint[] corners = Positions(coordinates, maximumPoints, ref points, minimum: 2);
                if (corners.Length != 2)
                    throw new GeoJsonException("An Envelope requires exactly two positions: [[west, north], [east, south]].");
                return new GeoRectangle(south: corners[1].Latitude, west: corners[0].Longitude, north: corners[0].Latitude, east: corners[1].Longitude);
            }
            case "circle":
            {
                GeoPoint centre = Position(coordinates, maximumPoints, ref points);
                if (!value.TryGetProperty("radius", out JsonElement radius) || !radius.TryGetDouble(out double metres) || !double.IsFinite(metres) || metres <= 0)
                    throw new GeoJsonException("A Circle requires a positive \"radius\" in metres.");
                return new GeoCircle(centre.Latitude, centre.Longitude, metres);
            }
            default:
                throw new GeoJsonException($"Shape type '{type}' is not supported.");
        }
    }

    private static GeoPolygon Polygon(JsonElement rings, int maximumPoints, ref int points)
    {
        JsonElement[] ringElements = Array(rings).ToArray();
        if (ringElements.Length == 0)
            throw new GeoJsonException("A Polygon requires at least one ring.");
        GeoPoint[] shell = Positions(ringElements[0], maximumPoints, ref points, minimum: 4);
        List<GeoPoint[]> holes = [];
        for (int i = 1; i < ringElements.Length; i++)
            holes.Add(Positions(ringElements[i], maximumPoints, ref points, minimum: 4));
        return new GeoPolygon(shell, holes.Count == 0 ? null : holes);
    }

    private static GeoPoint[] Positions(JsonElement array, int maximumPoints, ref int points, int minimum)
    {
        List<GeoPoint> result = [];
        foreach (JsonElement position in Array(array))
            result.Add(Position(position, maximumPoints, ref points));
        if (result.Count < minimum)
            throw new GeoJsonException($"The shape requires at least {minimum} positions.");
        return result.ToArray();
    }

    private static GeoPoint Position(JsonElement position, int maximumPoints, ref int points)
    {
        if (position.ValueKind != JsonValueKind.Array || position.GetArrayLength() is < 2 or > 3
            || !position[0].TryGetDouble(out double longitude) || !position[1].TryGetDouble(out double latitude))
            throw new GeoJsonException("A position must be a [lon, lat] array.");
        if (++points > maximumPoints)
            throw new GeoJsonException($"The shape exceeds the configured limit of {maximumPoints} points.");
        if (!FieldValueCodec.TryCreatePoint(latitude, longitude, out GeoPoint point, out string error))
            throw new GeoJsonException(error);
        return point;
    }

    private static IEnumerable<JsonElement> Array(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw new GeoJsonException("Shape coordinates must be arrays.");

    private static GeoGeometryCollection Collection(List<IGeoGeometry> parts) =>
        parts.Count == 0 ? throw new GeoJsonException("A multi-part shape requires at least one part.") : new GeoGeometryCollection(parts);

    private sealed class GeoJsonException(string message) : Exception(message);
}

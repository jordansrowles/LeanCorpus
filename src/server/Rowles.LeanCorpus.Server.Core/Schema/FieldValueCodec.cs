using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Core.Analysis;

namespace Rowles.LeanCorpus.Server.Core.Schema;

/// <summary>
/// Converts field values the same way for indexing and for query bounds, so that a query value always matches the
/// indexed form of the same input.
/// </summary>
internal static class FieldValueCodec
{
    internal const string EpochMillis = "epoch_millis";
    internal const string EpochSeconds = "epoch_seconds";

    /// <summary>Named date formats; any other format string is a custom .NET exact format.</summary>
    internal static readonly string[] NamedDateFormats = ["iso8601", EpochMillis, EpochSeconds];

    /// <summary>Built-in keyword normalisers and the token filters each one applies.</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> BuiltInNormalisers = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["lowercase"] = ["lowercase"],
        ["accent_folding"] = ["accent_folding"],
        ["lowercase_accent_folding"] = ["lowercase", "accent_folding"],
        ["text_folding"] = ["text_folding"],
        ["lowercase_text_folding"] = ["lowercase", "text_folding"],
    };

    private const DateTimeStyles UtcStyles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    #region Dates

    /// <summary>Reads a document value for a DateTime field, as unix milliseconds at the field's resolution.</summary>
    internal static bool TryReadDate(IndexFieldDefinition field, JsonElement value, out long milliseconds, out string error)
    {
        milliseconds = 0;
        if (IsEpoch(field.DateFormat))
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long epoch))
            {
                error = $"Field '{field.Name}' requires a JSON integer in {field.DateFormat} format.";
                return false;
            }
            return TryFromEpoch(field, epoch, out milliseconds, out error);
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"Field '{field.Name}' requires a date-time string in {Describe(field.DateFormat)} format.";
            return false;
        }
        return TryParseDate(field, value.GetString()!, out milliseconds, out error);
    }

    /// <summary>Parses a date-time string (a query bound, or a document value) in the field's format.</summary>
    internal static bool TryParseDate(IndexFieldDefinition field, string value, out long milliseconds, out string error)
    {
        milliseconds = 0;
        error = string.Empty;
        if (IsEpoch(field.DateFormat))
        {
            if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long epoch))
            {
                error = $"'{value}' is not a {field.DateFormat} value for field '{field.Name}'.";
                return false;
            }
            return TryFromEpoch(field, epoch, out milliseconds, out error);
        }

        bool parsed = field.DateFormat is null
            ? DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, UtcStyles, out DateTimeOffset timestamp)
            : DateTimeOffset.TryParseExact(value, field.DateFormat, CultureInfo.InvariantCulture, UtcStyles, out timestamp);
        if (!parsed)
        {
            error = $"'{value}' is not a date-time in {Describe(field.DateFormat)} format for field '{field.Name}'.";
            return false;
        }
        milliseconds = Truncate(timestamp.ToUnixTimeMilliseconds(), field.DateResolution);
        return true;
    }

    /// <summary>Returns a validation error for a DateTime field's format, or <see langword="null"/>.</summary>
    internal static string? ValidateDateFormat(string? format)
    {
        if (format is null || IsEpoch(format))
            return null;
        if (format.Length is 0 or > 64 || format.Any(char.IsControl))
            return "A custom date format must be between 1 and 64 printable characters.";
        try
        {
            DateTimeOffset sample = new(2001, 2, 3, 4, 5, 6, 7, TimeSpan.Zero);
            string text = sample.ToString(format, CultureInfo.InvariantCulture);
            if (!DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, UtcStyles, out _))
                return $"The date format '{format}' cannot read back the values it writes.";
            return null;
        }
        catch (FormatException)
        {
            return $"'{format}' is not a valid .NET date format string.";
        }
    }

    private static bool TryFromEpoch(IndexFieldDefinition field, long epoch, out long milliseconds, out string error)
    {
        error = string.Empty;
        milliseconds = 0;
        if (field.DateFormat == EpochSeconds)
        {
            if (epoch is > long.MaxValue / 1_000 or < long.MinValue / 1_000)
            {
                error = $"The {EpochSeconds} value for field '{field.Name}' is out of range.";
                return false;
            }
            epoch *= 1_000;
        }
        milliseconds = Truncate(epoch, field.DateResolution);
        return true;
    }

    private static long Truncate(long milliseconds, DateResolution resolution)
    {
        long unit = resolution switch
        {
            DateResolution.Seconds => 1_000L,
            DateResolution.Minutes => 60_000L,
            DateResolution.Hours => 3_600_000L,
            DateResolution.Days => 86_400_000L,
            _ => 1L,
        };
        // Floor, so that instants before the epoch truncate towards the start of their unit as well.
        return unit == 1 ? milliseconds : milliseconds - (((milliseconds % unit) + unit) % unit);
    }

    private static bool IsEpoch(string? format) => format is EpochMillis or EpochSeconds;

    private static string Describe(string? format) => format ?? "ISO 8601";

    #endregion

    #region Keywords

    /// <summary>Builds the analyser for a keyword normaliser, or returns <see langword="null"/> when there is none.</summary>
    internal static IAnalyser? CreateNormaliser(string? name, IndexSchema schema)
    {
        if (name is null)
            return null;
        if (schema.Analysis.TryGetValue(name, out AnalysisDefinition? custom))
            return AnalysisComponentRegistry.Create(name, custom);
        return BuiltInNormalisers.TryGetValue(name, out string[]? filters)
            ? AnalysisComponentRegistry.Create(name, new AnalysisDefinition("keyword", [], filters))
            : throw new ArgumentException($"Normaliser '{name}' is not defined.");
    }

    /// <summary>Applies a field's normaliser to one keyword value.</summary>
    internal static string NormaliseKeyword(CompiledFieldDefinition field, string value)
    {
        if (field.Normaliser is null)
            return value;
        TokenCollector tokens = TokenCollector.Analyse(field.Normaliser, value, maximumTokens: 1_024);
        if (tokens.Tokens.Count == 1)
            return tokens.Tokens[0].Term;
        StringBuilder joined = new(value.Length);
        foreach (AnalysedToken token in tokens.Tokens)
            joined.Append(token.Term);
        return joined.ToString();
    }

    #endregion

    #region IP addresses

    /// <summary>Parses an IPv4 or IPv6 address.</summary>
    internal static bool TryParseIp(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(value) || !IPAddress.TryParse(value, out IPAddress? parsed))
            return false;
        // A scoped IPv6 address (fe80::1%eth0) names a local interface, not a stable value. ScopeId throws for IPv4.
        if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && parsed.ScopeId != 0)
            return false;
        address = parsed;
        return true;
    }

    /// <summary>The lowest address of an address family.</summary>
    internal static IPAddress LowestAddress(IPAddress sample) =>
        sample.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;

    /// <summary>The highest address of an address family.</summary>
    internal static IPAddress HighestAddress(IPAddress sample) =>
        sample.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? IPAddress.Broadcast
            : new IPAddress(Enumerable.Repeat((byte)0xff, 16).ToArray());

    #endregion

    #region Geo points

    /// <summary>
    /// Reads a geo point from <c>{"lat":..,"lon":..}</c>, a GeoJSON <c>[lon, lat]</c> array or a <c>"lat,lon"</c>
    /// string.
    /// </summary>
    internal static bool TryReadGeoPoint(JsonElement value, out GeoPoint point, out string error)
    {
        point = default;
        error = "A geo point must be {\"lat\":..,\"lon\":..}, a [lon, lat] array or a \"lat,lon\" string.";
        double latitude, longitude;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                if (!value.TryGetProperty("lat", out JsonElement lat) || !value.TryGetProperty("lon", out JsonElement lon)
                    || !lat.TryGetDouble(out latitude) || !lon.TryGetDouble(out longitude))
                    return false;
                break;
            case JsonValueKind.Array:
                if (value.GetArrayLength() != 2 || !value[0].TryGetDouble(out longitude) || !value[1].TryGetDouble(out latitude))
                    return false;
                break;
            case JsonValueKind.String:
                string[] parts = value.GetString()!.Split(',');
                if (parts.Length != 2
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out latitude)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out longitude))
                    return false;
                break;
            default:
                return false;
        }
        return TryCreatePoint(latitude, longitude, out point, out error);
    }

    /// <summary>Creates a geo point after checking that it lies on the globe.</summary>
    internal static bool TryCreatePoint(double latitude, double longitude, out GeoPoint point, out string error)
    {
        point = default;
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180)
        {
            error = "Latitude must be between -90 and 90 and longitude between -180 and 180.";
            return false;
        }
        error = string.Empty;
        point = new GeoPoint(latitude, longitude);
        return true;
    }

    #endregion
}

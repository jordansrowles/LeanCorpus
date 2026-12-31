using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Server.Core.Schema;
using ServerFieldType = Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>Maps Community JSON documents using the persisted index schema.</summary>
internal static class ServerDocumentMapper
{
    private const string SchemaValidation = ApiFailureCodes.SchemaValidation;

    internal const string DocumentIdField = "_id";
    internal const string RawDocumentField = "_raw";

    internal static bool TryMap(
        string documentId,
        JsonElement document,
        CompiledIndexSchema schema,
        long maximumDocumentBytes,
        int maximumShapePoints,
        out LeanDocument? result,
        out string code,
        out string message)
    {
        result = null;
        code = string.Empty;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(documentId))
            return Fail(ApiFailureCodes.InvalidDocumentId, "Document IDs are required.", out code, out message);
        if (document.ValueKind != JsonValueKind.Object)
            return Fail(ApiFailureCodes.InvalidDocument, "Documents must be JSON objects.", out code, out message);
        if (Encoding.UTF8.GetByteCount(document.GetRawText()) > maximumDocumentBytes)
            return Fail(ApiFailureCodes.DocumentTooLarge, "The document exceeds the configured size limit.", out code, out message);

        LeanDocument mapped = new();
        mapped.Add(new StringField(DocumentIdField, documentId));
        foreach (JsonProperty property in document.EnumerateObject())
        {
            if (!TryGetName(property, out string name))
                return Fail(ApiFailureCodes.InvalidDocument, "A field name is not valid Unicode text.", out code, out message);
            if (!schema.Fields.TryGetValue(name, out CompiledFieldDefinition? field))
                return Fail(ApiFailureCodes.UnknownField, $"Field '{name}' is not present in the index schema.", out code, out message);
            if (!TryMapValue(mapped, name, property.Value, field, maximumShapePoints, out code, out message))
                return false;
        }

        // Community 0.1 retains source JSON for bounded document browsing and IncludeDocuments responses.
        mapped.Add(new TextField(RawDocumentField, document.GetRawText(), stored: true));
        result = mapped;
        return true;
    }

    private static bool TryGetName(JsonProperty property, out string name)
    {
        try
        {
            name = property.Name;
            return true;
        }
        catch (InvalidOperationException)
        {
            // JSON may escape half of a surrogate pair, which is not text.
            name = string.Empty;
            return false;
        }
    }

    private static bool TryMapValue(LeanDocument target, string name, JsonElement value, CompiledFieldDefinition field, int maximumShapePoints, out string code, out string message)
    {
        code = string.Empty;
        message = string.Empty;
        // A vector and a GeoJSON [lon, lat] position are single values written as arrays.
        if (value.ValueKind == JsonValueKind.Array && field.Source.Type is not (ServerFieldType.Vector or ServerFieldType.GeoPoint))
        {
            if (!field.Source.MultiValued)
                return Fail(ApiFailureCodes.MultiValueNotAllowed, $"Field '{name}' does not accept arrays.", out code, out message);
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (!TryMapScalar(target, name, item, field, maximumShapePoints, out code, out message))
                    return false;
            }
            return true;
        }
        return TryMapScalar(target, name, value, field, maximumShapePoints, out code, out message);
    }

    private static bool TryMapScalar(LeanDocument target, string name, JsonElement value, CompiledFieldDefinition field, int maximumShapePoints, out string code, out string message)
    {
        code = string.Empty;
        message = string.Empty;
        try
        {
            bool indexed = field.Source.Indexed;
            bool stored = field.Source.Stored;
            switch (field.Source.Type)
            {
                case ServerFieldType.Text:
                    if (value.ValueKind != JsonValueKind.String)
                        return Fail(SchemaValidation, $"Field '{name}' requires a JSON string.", out code, out message);
                    AddText(target, name, value.GetString() ?? string.Empty, indexed, stored);
                    return true;
                case ServerFieldType.Keyword:
                    if (value.ValueKind != JsonValueKind.String)
                        return Fail(SchemaValidation, $"Field '{name}' requires a JSON string.", out code, out message);
                    AddKeyword(target, name, FieldValueCodec.NormaliseKeyword(field, value.GetString() ?? string.Empty), indexed, stored);
                    return true;
                case ServerFieldType.Int64:
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long integer))
                        return Fail(SchemaValidation, $"Field '{name}' requires a JSON integer.", out code, out message);
                    AddInt64(target, name, integer, indexed, stored);
                    return true;
                case ServerFieldType.Double:
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number) || !double.IsFinite(number))
                        return Fail(SchemaValidation, $"Field '{name}' requires a finite JSON number.", out code, out message);
                    AddDouble(target, name, number, indexed, stored);
                    return true;
                case ServerFieldType.Boolean:
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Fail(SchemaValidation, $"Field '{name}' requires a JSON Boolean.", out code, out message);
                    AddKeyword(target, name, value.GetBoolean() ? "true" : "false", indexed, stored);
                    return true;
                case ServerFieldType.DateTime:
                    if (!FieldValueCodec.TryReadDate(field.Source, value, out long timestamp, out string dateError))
                        return Fail(SchemaValidation, dateError, out code, out message);
                    AddInt64(target, name, timestamp, indexed, stored);
                    return true;
                case ServerFieldType.GeoPoint:
                    if (!FieldValueCodec.TryReadGeoPoint(value, out GeoPoint point, out string pointError))
                        return Fail(SchemaValidation, $"Field '{name}': {pointError}", out code, out message);
                    if (indexed)
                        target.Add(new GeoPointField(name, point.Latitude, point.Longitude));
                    else if (stored)
                        target.Add(new StoredField(name, string.Create(CultureInfo.InvariantCulture, $"{point.Latitude},{point.Longitude}")));
                    return true;
                case ServerFieldType.GeoShape:
                    if (!GeoJsonReader.TryRead(value, maximumShapePoints, out IGeoGeometry? shape, out string shapeError))
                        return Fail(SchemaValidation, $"Field '{name}': {shapeError}", out code, out message);
                    if (indexed)
                        target.Add(new LatLonShapeField(name, shape!));
                    else if (stored)
                        target.Add(new StoredField(name, value.GetRawText()));
                    return true;
                case ServerFieldType.Ip:
                    if (value.ValueKind != JsonValueKind.String || !FieldValueCodec.TryParseIp(value.GetString(), out System.Net.IPAddress address))
                        return Fail(SchemaValidation, $"Field '{name}' requires an IPv4 or IPv6 address string.", out code, out message);
                    if (indexed)
                        target.Add(new InetAddressField(name, address));
                    else if (stored)
                        target.Add(new StoredField(name, address.ToString()));
                    return true;
                case ServerFieldType.Binary:
                    if (value.ValueKind != JsonValueKind.String)
                        return Fail(SchemaValidation, $"Field '{name}' requires a base64 JSON string.", out code, out message);
                    byte[] bytes = Convert.FromBase64String(value.GetString()!);
                    if (field.Source.Stored)
                        target.Add(new BinaryField(name, bytes));
                    return true;
                case ServerFieldType.Vector:
                    if (value.ValueKind != JsonValueKind.Array)
                        return Fail(SchemaValidation, $"Vector field '{name}' requires a JSON number array.", out code, out message);
                    float[] vector = value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out float component) && float.IsFinite(component) ? component : float.NaN).ToArray();
                    if (vector.Length != field.Source.VectorDimensions || vector.Any(float.IsNaN))
                        return Fail(SchemaValidation, $"Vector field '{name}' requires exactly {field.Source.VectorDimensions} finite numbers.", out code, out message);
                    target.Add(new VectorField(name, vector));
                    return true;
                default:
                    return Fail(SchemaValidation, $"Field '{name}' has an unsupported type.", out code, out message);
            }
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or InvalidOperationException)
        {
            return Fail(SchemaValidation, $"Field '{name}' is invalid: {exception.Message}", out code, out message);
        }
    }

    private static void AddText(LeanDocument target, string name, string value, bool indexed, bool stored)
    {
        if (indexed)
            target.Add(new TextField(name, value, stored));
        else if (stored)
            target.Add(new StoredField(name, value));
    }

    // Doc values follow the field usage the compiled engine schema declares.
    private static void AddKeyword(LeanDocument target, string name, string value, bool indexed, bool stored)
    {
        if (indexed)
            target.Add(new StringField(name, value, stored));
        else if (stored)
            target.Add(new StoredField(name, value));
    }

    private static void AddInt64(LeanDocument target, string name, long value, bool indexed, bool stored)
    {
        if (indexed)
            target.Add(new Int64Field(name, value, stored));
        else if (stored)
            target.Add(new StoredField(name, value));
    }

    private static void AddDouble(LeanDocument target, string name, double value, bool indexed, bool stored)
    {
        if (indexed)
            target.Add(new NumericField(name, value, stored));
        else if (stored)
            target.Add(new StoredField(name, value));
    }

    private static bool Fail(string failureCode, string failureMessage, out string code, out string message)
    {
        code = failureCode;
        message = failureMessage;
        return false;
    }
}

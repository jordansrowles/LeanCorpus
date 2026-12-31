using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Google.Protobuf;
using Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Client;

/// <summary>Converts documents to and from the UTF-8 JSON bytes the API carries.</summary>
public static class DocumentJson
{
    /// <summary>Wraps a JSON object string.</summary>
    public static ByteString FromJson(string json) => ByteString.CopyFromUtf8(json);

    /// <summary>Serialises a value with source-generated metadata (Native AOT safe).</summary>
    public static ByteString From<T>(T value, JsonTypeInfo<T> typeInfo) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    /// <summary>Deserialises a document with source-generated metadata (Native AOT safe).</summary>
    public static T? To<T>(ByteString json, JsonTypeInfo<T> typeInfo) => json.IsEmpty ? default : JsonSerializer.Deserialize(json.Span, typeInfo);

    /// <summary>Returns the document as a JSON string, or an empty string when the hit carried none.</summary>
    public static string ToJson(ByteString json) => json.IsEmpty ? string.Empty : Encoding.UTF8.GetString(json.Span);

    /// <summary>Creates an index operation.</summary>
    public static DocumentOperation Index(string documentId, string json) =>
        new() { Kind = DocumentOperationKind.DocumentOperationIndex, DocumentId = documentId, DocumentJson = FromJson(json) };

    /// <summary>Creates a delete operation.</summary>
    public static DocumentOperation Delete(string documentId) =>
        new() { Kind = DocumentOperationKind.DocumentOperationDelete, DocumentId = documentId };
}

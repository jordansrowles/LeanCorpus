using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

internal static partial class GrpcContractMapper
{
    #region Documents

    internal static DocumentOperationKind ToContract(V1.DocumentOperationKind kind) => kind switch
    {
        V1.DocumentOperationKind.DocumentOperationIndex => DocumentOperationKind.Index,
        V1.DocumentOperationKind.DocumentOperationUpdate => DocumentOperationKind.Update,
        V1.DocumentOperationKind.DocumentOperationDelete => DocumentOperationKind.Delete,
        _ => throw InvalidArgument($"'{kind}' is not a valid document operation."),
    };

    internal static RequestedWriteDurability ToContract(V1.WriteDurability durability) => durability switch
    {
        V1.WriteDurability.Memory => RequestedWriteDurability.Memory,
        V1.WriteDurability.LocalFsync => RequestedWriteDurability.LocalFsync,
        V1.WriteDurability.Quorum => RequestedWriteDurability.Quorum,
        V1.WriteDurability.Replicated => RequestedWriteDurability.Replicated,
        _ => throw InvalidArgument($"'{durability}' is not a valid write durability."),
    };

    internal static BulkDocumentsRequest ToContract(string indexName, IEnumerable<V1.DocumentOperation> operations, bool refresh, string idempotencyKey, V1.WriteDurability durability) => new(
        indexName,
        operations.Select(operation => new BulkDocumentOperation(
            ToContract(operation.Kind),
            operation.DocumentId,
            ReadDocument(operation.DocumentJson, operation.DocumentId),
            string.IsNullOrWhiteSpace(operation.IdempotencyKey) ? null : operation.IdempotencyKey)).ToArray(),
        refresh,
        string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey,
        ToContract(durability));

    private static JsonElement? ReadDocument(ByteString json, string documentId)
    {
        if (json.IsEmpty)
            return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json.Memory);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw ToRpcException(new ApiFailure(ApiFailureCodes.InvalidDocument, $"Document '{documentId}' is not valid JSON. {JsonFailureText.Describe(exception)}"), null);
        }
    }

    internal static V1.DocumentResult ToGrpc(BulkDocumentResult item) => new()
    {
        DocumentId = item.DocumentId,
        Accepted = item.Accepted,
        Failure = ToGrpc(item.Failure),
    };

    internal static V1.WriteToken? ToGrpc(WriteToken? token)
    {
        if (token is null)
            return null;
        V1.WriteToken mapped = new() { Version = token.Version, IndexId = token.IndexId, SequenceNumber = token.SequenceNumber };
        if (token.CommitGeneration is { } generation) mapped.CommitGeneration = generation;
        if (token.ContentToken is { } content) mapped.ContentToken = content;
        return mapped;
    }

    #endregion

    #region JSON payloads

    internal static ByteString ToBytes(JsonElement? value) =>
        value is { } element ? ByteString.CopyFromUtf8(element.GetRawText()) : ByteString.Empty;

    /// <summary>Writes a cursor or sort-value list as JSON without reflection, so Int64 values stay exact.</summary>
    internal static ByteString WriteCursor(IReadOnlyList<object?>? values)
    {
        if (values is null)
            return ByteString.Empty;
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartArray();
            foreach (object? value in values)
            {
                switch (value)
                {
                    case null: writer.WriteNullValue(); break;
                    case string text: writer.WriteStringValue(text); break;
                    case bool flag: writer.WriteBooleanValue(flag); break;
                    case int number: writer.WriteNumberValue(number); break;
                    case long number: writer.WriteNumberValue(number); break;
                    case float number: writer.WriteNumberValue(number); break;
                    case double number: writer.WriteNumberValue(number); break;
                    case decimal number: writer.WriteNumberValue(number); break;
                    case JsonElement element: element.WriteTo(writer); break;
                    default: writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
                }
            }
            writer.WriteEndArray();
        }
        return ByteString.CopyFrom(buffer.WrittenSpan);
    }

    /// <summary>Reads a cursor written by <see cref="WriteCursor"/> into the JSON element values the executor decodes.</summary>
    internal static IReadOnlyList<object?>? ReadCursor(ByteString json)
    {
        if (json.IsEmpty)
            return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json.Memory);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw ToRpcException(new ApiFailure(ApiFailureCodes.InvalidSearchAfter, "Search-after must be a JSON array."), null);
            return document.RootElement.EnumerateArray()
                .Select(static element => element.ValueKind == JsonValueKind.Null ? null : (object?)element.Clone())
                .ToArray();
        }
        catch (JsonException exception)
        {
            throw ToRpcException(new ApiFailure(ApiFailureCodes.InvalidSearchAfter, $"Search-after is not valid JSON. {JsonFailureText.Describe(exception)}"), null);
        }
    }

    #endregion
}

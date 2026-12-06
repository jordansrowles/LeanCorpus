using System.Runtime.CompilerServices;
using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

namespace Rowles.LeanCorpus.AdminUI.Features.Documents;

/// <summary>One batch of documents read from NDJSON, with the lines it came from.</summary>
/// <param name="Number">The batch's position in the import, from 1.</param>
/// <param name="FirstLine">The first input line in the batch.</param>
/// <param name="LastLine">The last input line in the batch.</param>
/// <param name="Operations">The index operations, one per document.</param>
public sealed record NdjsonBatch(int Number, long FirstLine, long LastLine, IReadOnlyList<BulkDocumentOperation> Operations);

/// <summary>
/// Reads newline-delimited JSON documents in bounded batches, so a large file is never held in memory whole. Each
/// non-blank line must be a JSON object; its identifier is read from a named field. Reading stops at the first bad line.
/// </summary>
public static class NdjsonBatches
{
    /// <summary>Documents sent in one bulk request.</summary>
    public const int BatchSize = 500;

    /// <summary>Longest line accepted, in characters.</summary>
    public const int MaximumLineCharacters = 1_048_576;

    /// <summary>Reads the stream as batches of index operations, or reports the first line that cannot be imported.</summary>
    public static async IAsyncEnumerable<(NdjsonBatch? Batch, ApiFailure? Failure)> ReadAsync(
        Stream input,
        string identifierField,
        int batchSize = BatchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifierField);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        using StreamReader reader = new(input, leaveOpen: true);
        List<BulkDocumentOperation> operations = new(batchSize);
        long lineNumber = 0;
        long firstLine = 0;
        int batchNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (!TryRead(line, identifierField, lineNumber, out BulkDocumentOperation? operation, out ApiFailure? failure))
            {
                yield return (null, failure);
                yield break;
            }
            if (operations.Count == 0)
                firstLine = lineNumber;
            operations.Add(operation!);
            if (operations.Count == batchSize)
            {
                yield return (new NdjsonBatch(++batchNumber, firstLine, lineNumber, operations.ToArray()), null);
                operations.Clear();
            }
        }
        if (operations.Count > 0)
            yield return (new NdjsonBatch(++batchNumber, firstLine, lineNumber, operations.ToArray()), null);
    }

    private static bool TryRead(string line, string identifierField, long lineNumber, out BulkDocumentOperation? operation, out ApiFailure? failure)
    {
        operation = null;
        failure = null;
        if (line.Length > MaximumLineCharacters)
        {
            failure = new ApiFailure("invalid_request", $"Line {lineNumber} is longer than {MaximumLineCharacters:N0} characters.");
            return false;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                failure = new ApiFailure("invalid_request", $"Line {lineNumber} is not a JSON object.");
                return false;
            }
            string? identifier = root.TryGetProperty(identifierField, out JsonElement id) ? id.ValueKind switch
            {
                JsonValueKind.String => id.GetString(),
                JsonValueKind.Number => id.GetRawText(),
                _ => null,
            } : null;
            if (string.IsNullOrWhiteSpace(identifier))
            {
                failure = new ApiFailure("invalid_request", $"Line {lineNumber} has no '{identifierField}' text or number to use as the document identifier.");
                return false;
            }
            operation = new BulkDocumentOperation(DocumentOperationKind.Index, identifier, root.Clone());
            return true;
        }
        catch (JsonException exception)
        {
            failure = new ApiFailure("invalid_request", $"Line {lineNumber} is not valid JSON: {exception.Message}");
            return false;
        }
    }
}

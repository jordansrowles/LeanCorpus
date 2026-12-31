using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Documents;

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

        // Damaged text is refused. Replacing its bytes could give two documents one identifier.
        using StreamReader reader = new(input, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true), leaveOpen: true);
        BoundedLineReader lines = new(reader, MaximumLineCharacters);
        List<BulkDocumentOperation> operations = new(batchSize);
        long lineNumber = 0;
        long firstLine = 0;
        int batchNumber = 0;
        while (true)
        {
            NdjsonLine? next = null;
            bool damaged = false;
            try
            {
                next = await lines.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DecoderFallbackException)
            {
                damaged = true;
            }
            if (damaged)
            {
                yield return (null, new ApiFailure(ApiFailureCodes.InvalidRequest, $"The file is not valid UTF-8, somewhere after line {lineNumber}."));
                yield break;
            }
            if (next is not { } line)
                break;
            lineNumber++;
            if (line.TooLong)
            {
                yield return (null, new ApiFailure(ApiFailureCodes.InvalidRequest, $"Line {lineNumber} is longer than {MaximumLineCharacters:N0} characters."));
                yield break;
            }
            if (string.IsNullOrWhiteSpace(line.Text))
                continue;
            if (!TryRead(line.Text, identifierField, lineNumber, out BulkDocumentOperation? operation, out ApiFailure? failure))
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
        try
        {
            using JsonDocument document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"Line {lineNumber} is not a JSON object.");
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
                failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"Line {lineNumber} has no '{identifierField}' text or number to use as the document identifier.");
                return false;
            }
            operation = new BulkDocumentOperation(DocumentOperationKind.Index, identifier, root.Clone());
            return true;
        }
        catch (JsonException exception)
        {
            failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"Line {lineNumber} is not valid JSON. {JsonFailureText.Describe(exception)}");
            return false;
        }
    }

    /// <summary>One line, or a marker that it passed the length limit.</summary>
    private readonly record struct NdjsonLine(string Text, bool TooLong);

    /// <summary>
    /// Reads lines ending in <c>\n</c>, <c>\r\n</c> or <c>\r</c>, keeping at most the limit's characters of any one
    /// line, so an over-long line is refused without being held in memory.
    /// </summary>
    private sealed class BoundedLineReader(StreamReader reader, int maximumCharacters)
    {
        private readonly char[] _buffer = new char[16 * 1024];
        private readonly System.Text.StringBuilder _line = new();
        private int _position;
        private int _length;
        private bool _skipLineFeed;

        internal async ValueTask<NdjsonLine?> ReadAsync(CancellationToken cancellationToken)
        {
            _line.Clear();
            bool tooLong = false;
            bool readAny = false;
            while (true)
            {
                if (_position == _length)
                {
                    _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    _position = 0;
                    if (_length == 0)
                        return readAny ? new NdjsonLine(_line.ToString(), tooLong) : null;
                }
                if (_skipLineFeed)
                {
                    _skipLineFeed = false;
                    if (_buffer[_position] == '\n')
                    {
                        _position++;
                        continue;
                    }
                }
                readAny = true;
                int start = _position;
                int found = _buffer.AsSpan(start, _length - start).IndexOfAny('\n', '\r');
                int end = found < 0 ? -1 : start + found;
                int stop = end < 0 ? _length : end;
                if (!tooLong)
                {
                    int take = Math.Min(stop - start, maximumCharacters - _line.Length);
                    _line.Append(_buffer, start, take);
                    if (take < stop - start)
                    {
                        // Over the limit: keep reading to the end of the line, but discard it.
                        tooLong = true;
                        _line.Clear();
                    }
                }
                if (end < 0)
                {
                    _position = _length;
                    continue;
                }
                _position = end + 1;
                _skipLineFeed = _buffer[end] == '\r';
                return new NdjsonLine(tooLong ? string.Empty : _line.ToString(), tooLong);
            }
        }
    }
}

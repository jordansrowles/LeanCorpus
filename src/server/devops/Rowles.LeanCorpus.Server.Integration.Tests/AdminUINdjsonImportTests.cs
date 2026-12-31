using System.Text;
using Rowles.LeanCorpus.Server.AdminUI.Features.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class AdminUINdjsonImportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DocumentsAreReadInBoundedBatchesWithTheirLines()
    {
        string input = "{\"id\":\"a\",\"n\":1}\n\n{\"id\":2}\r\n{\"id\":\"c\"}\n";
        List<(NdjsonBatch? Batch, ApiFailure? Failure)> read = await ReadAsync(input, batchSize: 2);

        Assert.All(read, static item => Assert.Null(item.Failure));
        Assert.Equal(2, read.Count);
        NdjsonBatch first = read[0].Batch!;
        Assert.Equal((1, 1L, 3L), (first.Number, first.FirstLine, first.LastLine));
        Assert.Equal(["a", "2"], first.Operations.Select(static operation => operation.DocumentId));
        Assert.All(first.Operations, static operation => Assert.Equal(DocumentOperationKind.Index, operation.Kind));
        Assert.Equal(1, first.Operations[0].Document!.Value.GetProperty("n").GetInt32());
        NdjsonBatch second = read[1].Batch!;
        Assert.Equal((2, 4L, 4L), (second.Number, second.FirstLine, second.LastLine));
    }

    [Theory]
    [InlineData("[1,2]", "Line 2 is not a JSON object.")]
    [InlineData("{\"name\":\"no identifier\"}", "Line 2 has no 'id'")]
    [InlineData("{\"id\":true}", "Line 2 has no 'id'")]
    [InlineData("{\"id\":", "Line 2 is not valid JSON")]
    public async Task ReadingStopsAtTheFirstLineThatCannotBeImported(string badLine, string expected)
    {
        List<(NdjsonBatch? Batch, ApiFailure? Failure)> read = await ReadAsync("{\"id\":\"ok\"}\n" + badLine + "\n{\"id\":\"never\"}\n", batchSize: 10);

        (NdjsonBatch? batch, ApiFailure? failure) = Assert.Single(read);
        Assert.Null(batch);
        Assert.Equal("invalid_request", failure!.Code);
        Assert.StartsWith(expected, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedTextIsRefused(bool withMark)
    {
        byte[] damaged = [.. withMark ? Encoding.UTF8.Preamble : [], .. "{\"id\":\"tea"u8, 0x80, .. "\"}\n"u8];
        using MemoryStream stream = new(damaged);
        List<(NdjsonBatch? Batch, ApiFailure? Failure)> read = await NdjsonBatches.ReadAsync(stream, "id", 10, Ct).ToListAsync(Ct);
        Assert.Contains("not valid UTF-8", Assert.Single(read).Failure!.Message, StringComparison.Ordinal);

        using MemoryStream whole = new([.. withMark ? Encoding.UTF8.Preamble : [], .. "{\"id\":\"caf\u00e9\"}\n"u8]);
        read = await NdjsonBatches.ReadAsync(whole, "id", 10, Ct).ToListAsync(Ct);
        Assert.Equal("café", Assert.Single(Assert.Single(read).Batch!.Operations).DocumentId);
    }

    [Fact]
    public async Task ALineOfExactlyTheLimitIsReadAndALongerOneIsRefused()
    {
        const string prefix = "{\"id\":\"edge\",\"pad\":\"";
        string atLimit = prefix + new string('a', NdjsonBatches.MaximumLineCharacters - prefix.Length - 2) + "\"}";
        Assert.Equal(NdjsonBatches.MaximumLineCharacters, atLimit.Length);
        Assert.Equal("edge", Assert.Single(Assert.Single(await ReadAsync(atLimit + "\n", batchSize: 10)).Batch!.Operations).DocumentId);

        // Four times the limit on one line: refused by its length, without being read into one string.
        string tooLong = "{\"id\":\"long\",\"pad\":\"" + new string('a', NdjsonBatches.MaximumLineCharacters * 4) + "\"}";
        List<(NdjsonBatch? Batch, ApiFailure? Failure)> read = await ReadAsync("{\"id\":\"ok\"}\n" + tooLong + "\n{\"id\":\"never\"}\n", batchSize: 10);
        (NdjsonBatch? batch, ApiFailure? failure) = Assert.Single(read);
        Assert.Null(batch);
        Assert.StartsWith("Line 2 is longer than", failure!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CarriageReturnsEndLinesOnTheirOwn()
    {
        List<(NdjsonBatch? Batch, ApiFailure? Failure)> read = await ReadAsync("{\"id\":\"a\"}\r{\"id\":\"b\"}\r\n\r{\"id\":\"c\"}", batchSize: 10);

        NdjsonBatch batch = Assert.Single(read).Batch!;
        Assert.Equal(["a", "b", "c"], batch.Operations.Select(static operation => operation.DocumentId));
        Assert.Equal((1L, 4L), (batch.FirstLine, batch.LastLine));
    }

    [Fact]
    public async Task TheIdentifierFieldCanBeChosen()
    {
        List<(NdjsonBatch? Batch, ApiFailure? Failure)> read = await ReadAsync("{\"sku\":\"x-1\",\"id\":\"ignored\"}", batchSize: 10, identifierField: "sku");

        Assert.Equal("x-1", Assert.Single(Assert.Single(read).Batch!.Operations).DocumentId);
    }

    private static async Task<List<(NdjsonBatch? Batch, ApiFailure? Failure)>> ReadAsync(string input, int batchSize, string identifierField = "id")
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(input));
        List<(NdjsonBatch?, ApiFailure?)> read = [];
        await foreach ((NdjsonBatch?, ApiFailure?) item in NdjsonBatches.ReadAsync(stream, identifierField, batchSize, Ct))
            read.Add(item);
        return read;
    }
}

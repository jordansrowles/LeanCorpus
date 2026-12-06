using System.Text;
using Rowles.LeanCorpus.AdminUI.Features.Documents;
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

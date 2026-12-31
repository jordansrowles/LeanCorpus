using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;

namespace Rowles.LeanCorpus.Server.Abstractions.Tests;

/// <summary>A caller learns where its JSON is wrong, and nothing about the types that read it.</summary>
[Area(TestArea.Server)]
public sealed class JsonFailureTextTests
{
    [Theory]
    [InlineData("""{"indexName":"books","operations":7}""", "At '$.operations': The value is not one this request accepts.")]
    [InlineData("""{"indexName":"books","operations":[{"documentId":{}}]}""", "At '$.operations[0].documentId': The value is not one this request accepts.")]
    [InlineData("7", "The value is not one this request accepts.")]
    public void WrongShape_NamesThePlace(string json, string expected) => Assert.Equal(expected, Describe(json));

    [Theory]
    [InlineData("""{"indexName":"books","operations":[}""")]
    [InlineData("{")]
    [InlineData("")]
    public void WrongSyntax_SaysWhatIsWrong(string json)
    {
        string text = Describe(json);

        Assert.Contains("LineNumber: 0", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Rowles", text, StringComparison.Ordinal);
        Assert.DoesNotContain("System.", text, StringComparison.Ordinal);
    }

    private static string Describe(string json) =>
        JsonFailureText.Describe(Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize(json, ServerJsonSerialiserContext.Default.BulkDocumentsRequest)));
}

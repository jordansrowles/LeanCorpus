using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>A JSON array in a text field gives a document several values. The engine settings decide how far apart they are.</summary>
[Area(TestArea.Server)]
public sealed class RepeatedTextValueTests
{
    private static readonly IndexFieldDefinition[] Fields = [new IndexFieldDefinition("names", IndexFieldType.Text, true, true, MultiValued: true)];

    [Theory]
    [InlineData(null, 0, false)]
    [InlineData(null, 99, false)]
    [InlineData(null, 100, true)]
    [InlineData(0, 0, true)]
    [InlineData(5, 4, false)]
    [InlineData(5, 5, true)]
    public async Task TheEngineSettingDecidesWhetherAPhraseMatchesAcrossValues(int? gap, int slop, bool acrossValues)
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields, options =>
        {
            if (gap is { } positions)
                options.EngineProfile = LeanCorpusConfigurationProfile.BuiltIn.With(engine => engine.IndexWriter.RepeatedValuePositionGap = positions);
        });
        await scope.IndexAsync(
            ("across", """{"names":["john abraham","lincoln smith"]}"""),
            ("within", """{"names":["abraham lincoln"]}"""));

        string[] expected = acrossValues ? ["across", "within"] : ["within"];
        Assert.Equal(expected, await scope.IdsAsync(new PhraseQueryDefinition("names", ["abraham", "lincoln"], slop)));
    }
}

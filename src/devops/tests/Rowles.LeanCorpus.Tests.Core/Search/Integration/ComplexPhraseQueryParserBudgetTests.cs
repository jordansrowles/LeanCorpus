using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search.Parsing;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class ComplexPhraseQueryParserBudgetTests
{
    [Fact]
    public void Parse_ChargesAlternativeTermsToThePhraseTokenBudget()
    {
        var options = new QueryParserOptions { MaxPhraseTokens = 1 };
        var parser = new ComplexPhraseQueryParser("body", new StandardAnalyser(), options);

        var error = Assert.Throws<QueryParseException>(() => parser.Parse("\"(quick OR fast)\""));
        Assert.Contains("phrase token", error.Message, StringComparison.OrdinalIgnoreCase);
        // With room for both the same text is a query.
        Assert.NotNull(new ComplexPhraseQueryParser("body", new StandardAnalyser(), new QueryParserOptions { MaxPhraseTokens = 2 }).Parse("\"(quick OR fast)\""));
    }
}

using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Core.Configuration;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class InspectionAndAnalysisTests
{
    private static readonly IReadOnlyDictionary<string, AnalysisDefinition> Chains = new Dictionary<string, AnalysisDefinition>
    {
        ["folded"] = new("standard", [], ["lowercase", "accent_folding"]),
        ["codes"] = new("keyword", [], ["lowercase"]),
    };

    #region Analyse

    [Fact]
    public async Task FieldsAnalyseWithTheirOwnChainAndShowEachStage()
    {
        await using IndexScope scope = await OpenAsync();
        AnalyseResponse response = (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest("Café OLÉ", Field: "title", IncludeStages: true))).Value!;

        Assert.Equal("folded", response.Analyser);
        Assert.Equal([("cafe", 0, 0, 4), ("ole", 1, 5, 8)], response.Tokens.Select(token => (token.Term, token.Position, token.StartOffset, token.EndOffset)));
        Assert.False(response.IsTruncated);
        Assert.Equal(["tokeniser:standard", "filter:lowercase", "filter:accent_folding"], response.Stages!.Select(stage => stage.Name));
        Assert.Equal(["Café", "OLÉ"], response.Stages[0].Tokens.Select(token => token.Term));
        Assert.Equal(["café", "olé"], response.Stages[1].Tokens.Select(token => token.Term));

        AnalyseResponse keyword = (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest("ABC-123", Field: "code"))).Value!;
        Assert.Equal(("normaliser:codes", "abc-123"), (keyword.Analyser, Assert.Single(keyword.Tokens).Term));
        AnalyseResponse plain = (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest("Mixed Case", Field: "tag"))).Value!;
        Assert.Equal(("keyword", "Mixed Case"), (plain.Analyser, Assert.Single(plain.Tokens).Term));
        Assert.Null(plain.Stages);
    }

    [Theory]
    [InlineData("el", "ΛΌΓΟΣ", "λογ")]
    [InlineData("cs", "knihami", "knih")]
    [InlineData("pl", "domów", "dom")]
    [InlineData("hu", "könyveket", "konyv")]
    [InlineData("ro", "oraşului", "oras")]
    [InlineData("sv", "flickorna", "flick")]
    [InlineData("da", "drengene", "dreng")]
    [InlineData("no", "guttene", "gutt")]
    [InlineData("nb", "guttene", "gutt")]
    [InlineData("nn", "guttene", "gutt")]
    [InlineData("fi", "talossa", "talo")]
    public async Task EuropeanLanguagesCanBeNamedInASchema(string analyser, string text, string expected)
    {
        await using IndexScope scope = await IndexScope.OpenAsync([new IndexFieldDefinition("body", IndexFieldType.Text, true, true, Analyser: analyser)]);
        AnalyseResponse response = (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest(text, Field: "body"))).Value!;
        Assert.Equal(expected, Assert.Single(response.Tokens).Term);
    }

    [Fact]
    public async Task NamedInlineAndServerLevelAnalysisFollowTheSameRules()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumAnalyseTokens = 3);
        Assert.Equal(["running"], (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest("RUNNING", Analyser: "folded"))).Value!.Tokens.Select(token => token.Term));
        Assert.Equal(["run"], (await scope.Server.AnalyseAsync(null, new AnalyseRequest("running", Analyser: "en"))).Value!.Tokens.Select(token => token.Term));
        AnalyseResponse inline = (await scope.Server.AnalyseAsync(null, new AnalyseRequest("A b C d E", Definition: new AnalysisDefinition("whitespace", [], ["lowercase"]), IncludeStages: true))).Value!;
        Assert.Equal(("inline", true, 3), (inline.Analyser, inline.IsTruncated, inline.Tokens.Count));
        Assert.Equal(2, inline.Stages!.Count);

        Assert.Equal("invalid_analyse_request", (await scope.Server.AnalyseAsync(null, new AnalyseRequest("x", Analyser: "folded"))).Failure?.Code);
        Assert.Equal("invalid_analyse_request", (await scope.Server.AnalyseAsync(null, new AnalyseRequest("x", Field: "title"))).Failure?.Code);
        Assert.Equal("invalid_analyse_request", (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest("x", Field: "count"))).Failure?.Code);
        Assert.Equal("invalid_analyse_request", (await scope.Server.AnalyseAsync(IndexScope.IndexName, new AnalyseRequest("x", Field: "title", Analyser: "en"))).Failure?.Code);
        Assert.Equal("invalid_analyse_request", (await scope.Server.AnalyseAsync(null, new AnalyseRequest("x", Definition: new AnalysisDefinition("nope", [], [])))).Failure?.Code);
        Assert.Equal("invalid_analyse_request", (await scope.Server.AnalyseAsync(null, new AnalyseRequest(new string('a', 10_001)))).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.AnalyseAsync("missing", new AnalyseRequest("x"))).Failure?.Code);
    }

    #endregion

    #region Typed inspection

    [Fact]
    public async Task TermsPageInOrdinalOrderWithStatistics()
    {
        await using IndexScope scope = await OpenAsync();
        await scope.Server.CommitAsync(IndexScope.IndexName);

        TermsInspectionResponse first = (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("title", Limit: 3))).Value!;
        Assert.Equal(["apple", "banana", "cafe"], first.Terms.Select(term => term.Term));
        Assert.Equal((2, 3L), (first.Terms[0].DocumentFrequency, first.Terms[0].TotalTermFrequency));
        Assert.Equal("cafe", first.NextAfter);
        Assert.NotNull(first.CommitGeneration);

        TermsInspectionResponse rest = (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("title", After: first.NextAfter, Limit: 10))).Value!;
        Assert.Equal(["cherry", "ole"], rest.Terms.Select(term => term.Term));
        Assert.Null(rest.NextAfter);
        Assert.Equal(["cherry", "cafe"], (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("title", Prefix: "c"))).Value!.Terms.Select(term => term.Term).Reverse());
        Assert.Equal(["a", "b", "c"], (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("_id"))).Value!.Terms.Select(term => term.Term));

        Assert.Equal("invalid_inspection_field", (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("count"))).Failure?.Code);
        Assert.Equal("invalid_inspection_limit", (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("title", Limit: 0))).Failure?.Code);
    }

    [Fact]
    public async Task PostingsPageByDocumentAndNameTheServerDocument()
    {
        await using IndexScope scope = await OpenAsync();
        await scope.Server.CommitAsync(IndexScope.IndexName);

        PostingsInspectionResponse first = (await scope.Server.InspectPostingsAsync(IndexScope.IndexName, new PostingsInspectionRequest("title", "apple", Limit: 1))).Value!;
        InspectedPosting posting = Assert.Single(first.Postings);
        Assert.Equal(("a", 2), (posting.DocumentId, posting.Frequency));
        Assert.Equal([0, 2], posting.Positions);
        Assert.Equal(posting.InternalDocumentId, first.NextAfterDocument);

        PostingsInspectionResponse second = (await scope.Server.InspectPostingsAsync(IndexScope.IndexName, new PostingsInspectionRequest("title", "apple", first.NextAfterDocument, Limit: 1, IncludePositions: false))).Value!;
        Assert.Equal("c", Assert.Single(second.Postings).DocumentId);
        Assert.Null(second.Postings[0].Positions);
        Assert.Null(second.NextAfterDocument);
        Assert.Empty((await scope.Server.InspectPostingsAsync(IndexScope.IndexName, new PostingsInspectionRequest("title", "missing"))).Value!.Postings);
    }

    [Fact]
    public async Task DocumentsCommitsAndFieldStatisticsDescribeTheLatestCommit()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumInspectionValueLength = 8);
        await scope.Server.CommitAsync(IndexScope.IndexName);

        DocumentInspectionResponse document = (await scope.Server.InspectDocumentAsync(IndexScope.IndexName, "b")).Value!;
        Assert.Equal("b", document.DocumentId);
        Assert.Equal(["b"], document.StoredFields["_id"]);
        Assert.True(document.IsTruncated);
        Assert.All(document.StoredFields.Values.SelectMany(values => values), value => Assert.True(value.Length <= 8));
        Assert.Equal("document_not_found", (await scope.Server.InspectDocumentAsync(IndexScope.IndexName, "zzz")).Failure?.Code);

        CommitInspectionResponse commit = (await scope.Server.InspectCommitAsync(IndexScope.IndexName)).Value!;
        Assert.Equal((3, 3, 0), (commit.DocumentCount, commit.LiveDocumentCount, commit.DeletedDocumentCount));
        Assert.NotEmpty(commit.Segments);
        Assert.All(commit.Segments, segment => Assert.NotEmpty(segment.Files));
        Assert.False(commit.HasUnsupportedFutureFormat);

        FieldStatisticsResponse fields = (await scope.Server.InspectFieldStatisticsAsync(IndexScope.IndexName)).Value!;
        InspectedField title = Assert.Single(fields.Fields, field => field.Name == "title");
        Assert.Equal(("Text", 5L), (title.SchemaType, title.UniqueTermCount));
        Assert.Contains(fields.Fields, field => field.Name == "_id" && field.SchemaType is null);
    }

    [Fact]
    public async Task TypedInspectionNeedsTheInspectionPolicy()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumInspectionItems = 5);
        Assert.Equal("invalid_inspection_limit", (await scope.Server.InspectTermsAsync(IndexScope.IndexName, new TermsInspectionRequest("title", Limit: 6))).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.InspectCommitAsync("missing")).Failure?.Code);
        Assert.Equal("inspection_not_supported", (await scope.Server.InspectAsync(IndexScope.IndexName, new InspectionRequest(InspectionResource.Terms, 5))).Failure?.Code);
    }

    #endregion

    private static async Task<IndexScope> OpenAsync(Action<ServerCoreOptions>? configure = null)
    {
        IndexScope scope = await IndexScope.OpenAsync(
        [
            new IndexFieldDefinition("title", IndexFieldType.Text, true, true, Analyser: "folded"),
            new IndexFieldDefinition("code", IndexFieldType.Keyword, true, true, Normaliser: "codes"),
            new IndexFieldDefinition("tag", IndexFieldType.Keyword, true, true),
            new IndexFieldDefinition("count", IndexFieldType.Int64, true, true),
        ], configure, Chains);
        await scope.IndexAsync(
            ("a", """{"title":"Apple banana apple","code":"A-1","tag":"x","count":1}"""),
            ("b", """{"title":"Café olé","code":"B-2","tag":"y","count":2}"""),
            ("c", """{"title":"Cherry apple","code":"C-3","tag":"z","count":3}"""));
        return scope;
    }
}

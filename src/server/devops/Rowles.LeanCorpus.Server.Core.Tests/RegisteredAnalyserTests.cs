using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Schema;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>Analysers that the host registers in code. They last for the life of the process, so each test has its own names.</summary>
public sealed class RegisteredAnalyserTests
{
    [Fact]
    public async Task ASchemaCanNameARegisteredAnalyser()
    {
        AnalyserFactory.Register("server.menu", "server-tests/menu/1", static () => Folded());
        await using IndexScope scope = await IndexScope.OpenAsync([Text("title", "Server.Menu"), Text("plain", "standard")]);
        await scope.IndexAsync(("one", """{"title":"Crème brûlée","plain":"Crème brûlée"}"""));

        Assert.Equal(["one"], await scope.IdsAsync(new MatchQueryDefinition("title", "creme")));
        Assert.Empty(await scope.IdsAsync(new MatchQueryDefinition("plain", "creme")));
        Assert.Contains("server.menu", (await scope.Server.GetCapabilitiesAsync()).Value!.Analysers);
        foreach (AnalyseRequest request in new[] { new AnalyseRequest("BRÛLÉE", Field: "title"), new AnalyseRequest("BRÛLÉE", Analyser: "server.menu") })
            Assert.Equal("brulee", Assert.Single((await scope.Server.AnalyseAsync(IndexScope.IndexName, request)).Value!.Tokens).Term);
    }

    [Fact]
    public async Task AChainInTheSchemaWinsOverARegisteredAnalyser()
    {
        AnalyserFactory.Register("server.shadowed", "server-tests/shadowed/1", static () => throw new InvalidOperationException("The registered analyser was used."));
        await using IndexScope scope = await IndexScope.OpenAsync(
            [Text("title", "server.shadowed")],
            analysis: new Dictionary<string, AnalysisDefinition> { ["server.shadowed"] = new("whitespace", [], ["lowercase"]) });
        await scope.IndexAsync(("one", """{"title":"Tea-Pot"}"""));

        Assert.Equal(["one"], await scope.IdsAsync(new TermQueryDefinition("title", "tea-pot")));
    }

    [Fact]
    public async Task AnUnknownAnalyserIsRefusedAndTheMessageSaysWhatToDo()
    {
        await using IndexScope scope = await IndexScope.OpenAsync([Text("title", "standard")]);
        // The factory alone would take the second one for Burmese and the third for English.
        foreach (string name in new[] { "server.unknown", "my-products", "en-products" })
        {
            var created = await scope.Server.CreateAsync(new CreateIndexRequest(
                "unknown",
                new IndexSchema([Text("title", name)], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, null, null)));
            Assert.Equal("invalid_schema", created.Failure?.Code);
            Assert.Contains($"'{name}'", created.Failure?.Message, StringComparison.Ordinal);
            Assert.Contains("AnalyserFactory.Register", created.Failure?.Message, StringComparison.Ordinal);

            var analysed = await scope.Server.AnalyseAsync(null, new AnalyseRequest("text", Analyser: name));
            Assert.Equal("invalid_analyse_request", analysed.Failure?.Code);
            Assert.Contains("AnalyserFactory.Register", analysed.Failure?.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AHostWithoutTheAnalyserOfAnExistingIndexNamesBothAtStartUp()
    {
        AnalyserFactory.Register("server.moved", "server-tests/moved/1", static () => Folded());
        Exception failure = await ReopenWithAsync("server.moved", "server.notthere", indexFirst: false);

        Assert.Contains($"'{IndexScope.IndexName}'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("'server.notthere'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("AnalyserFactory.Register", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewVersionOfTheAnalyserIsRefusedForAnIndexWithTheOldTerms()
    {
        AnalyserFactory.Register("server.version1", "server-tests/version/1", static () => Folded());
        AnalyserFactory.Register("server.version2", "server-tests/version/2", static () => new Analyser(new WhitespaceTokeniser()));

        Exception failure = await ReopenWithAsync("server.version1", "server.version2", indexFirst: true);

        Assert.Contains("server-tests/version/1", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("server-tests/version/2", failure.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Makes an index with one analyser, and opens it as a host would whose registration of that name differs.</summary>
    private static async Task<Exception> ReopenWithAsync(string before, string after, bool indexFirst)
    {
        string root;
        await using (IndexScope scope = await IndexScope.OpenAsync([Text("title", before)], deleteRoot: false))
        {
            root = scope.Root;
            if (indexFirst)
                await scope.IndexAsync(("one", """{"title":"Zoë Brontë"}"""));
        }
        try
        {
            string registry = Path.Combine(root, "registry.json");
            string made = await File.ReadAllTextAsync(registry, TestContext.Current.CancellationToken);
            Assert.Contains($"\"{before}\"", made, StringComparison.Ordinal);
            string changed = made.Replace($"\"{before}\"", $"\"{after}\"", StringComparison.Ordinal).Replace(Hash(before), Hash(after), StringComparison.Ordinal);
            Assert.DoesNotContain(Hash(before), changed, StringComparison.Ordinal);
            await File.WriteAllTextAsync(registry, changed, TestContext.Current.CancellationToken);
            Assert.Contains(Hash(before), made, StringComparison.Ordinal);
            return await Assert.ThrowsAnyAsync<Exception>(async () => (await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root })).Dispose());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Hash(string analyser) =>
        SchemaHash.Compute(new IndexSchema([Text("title", analyser)], new Dictionary<string, AnalysisDefinition>()), new IndexTopologySettings(1, 0));

    private static IndexFieldDefinition Text(string name, string analyser) => new(name, IndexFieldType.Text, true, true, Analyser: analyser);

    private static Analyser Folded() => new(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.General));
}

using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class SchemaValidationTests
{
    [Fact]
    public async Task AHostWithoutTheLexiconOfAnExistingIndexNamesBothAtStartUp()
    {
        string root = TemporaryRoot();
        try
        {
            using (LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root }))
            {
                Assert.Null((await server.CreateAsync(new CreateIndexRequest(
                    "news",
                    new IndexSchema([new IndexFieldDefinition("body", IndexFieldType.Text, true, true, Analyser: "standard")], new Dictionary<string, AnalysisDefinition>()),
                    new IndexTopologySettings(1, 0),
                    new MutableIndexSettings(null, null, "body", null)))).Failure);
            }
            // As if a host with the Japanese pack had made it.
            string registry = Path.Combine(root, "registry.json");
            string made = await File.ReadAllTextAsync(registry);
            Assert.Contains("\"standard\"", made, StringComparison.Ordinal);
            await File.WriteAllTextAsync(registry, made.Replace("\"standard\"", "\"ja\"", StringComparison.Ordinal));

            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root }));
            Assert.Contains("'news'", failure.Message, StringComparison.Ordinal);
            Assert.Contains("'ja' needs a lexicon", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ALanguageWithoutItsLexiconIsNotOfferedAndIsRefusedWithTheReason()
    {
        // No test in this project registers a language pack.
        string root = TemporaryRoot();
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            IReadOnlyList<string> offered = (await server.GetCapabilitiesAsync()).Value!.Analysers;
            Assert.Contains("ko", offered);
            foreach (string code in new[] { "zh", "ja", "th", "lo", "my", "km", "JA" })
            {
                Assert.DoesNotContain(code, offered);
                ApiFailure? created = (await server.CreateAsync(new CreateIndexRequest(
                    "language",
                    new IndexSchema([new IndexFieldDefinition("body", IndexFieldType.Text, true, true, Analyser: code)], new Dictionary<string, AnalysisDefinition>()),
                    new IndexTopologySettings(1, 0),
                    new MutableIndexSettings(null, null, "body", null)))).Failure;
                Assert.Equal("invalid_schema", created?.Code);
                Assert.Contains("needs a lexicon", created?.Message, StringComparison.Ordinal);
                ApiFailure? analysed = (await server.AnalyseAsync(null, new AnalyseRequest("text", Analyser: code))).Failure;
                Assert.Equal("invalid_analyse_request", analysed?.Code);
                Assert.Contains("needs a lexicon", analysed?.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MultiValueAndScalarTypeRulesAreEnforcedPerOperation()
    {
        string root = TemporaryRoot();
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest create = new(
                "typed",
                new IndexSchema(
                [
                    new IndexFieldDefinition("title", IndexFieldType.Text, true, true),
                    new IndexFieldDefinition("tags", IndexFieldType.Keyword, true, true, MultiValued: true),
                    new IndexFieldDefinition("number", IndexFieldType.Int64, true, true),
                    new IndexFieldDefinition("payload", IndexFieldType.Binary, false, true),
                    new IndexFieldDefinition("embedding", IndexFieldType.Vector, true, false, VectorDimensions: 2)
                ], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, "title", null));
            Assert.True((await server.CreateAsync(create)).IsSuccess);

            using JsonDocument valid = JsonDocument.Parse("{\"title\":\"valid\",\"tags\":[\"one\",\"two\"],\"number\":1,\"payload\":\"AQI=\",\"embedding\":[1,0]}");
            using JsonDocument titleArray = JsonDocument.Parse("{\"title\":[\"invalid\"]}");
            using JsonDocument fractional = JsonDocument.Parse("{\"number\":1.5}");
            using JsonDocument vector = JsonDocument.Parse("{\"embedding\":[1,0,2]}");
            using JsonDocument binary = JsonDocument.Parse("{\"payload\":\"not base64\"}");
            string[] wrong =
            [
                "{\"number\":\"1\"}", "{\"number\":true}", "{\"number\":9223372036854775808}", "{\"title\":1}", "{\"tags\":[1]}",
                "{\"payload\":1}", "{\"embedding\":\"1,0\"}", "{\"embedding\":[1,\"0\"]}", "{\"embedding\":[1,null]}",
                // Half of a surrogate pair is allowed in JSON and is not text.
                "{\"title\":\"\\ud800\"}", "{\"tags\":[\"\\udc00\"]}", "{\"\\ud800\":1}", "{\"unknown\":1}"
            ];
            var response = (await server.BulkAsync(new BulkDocumentsRequest("typed",
            [
                new BulkDocumentOperation(DocumentOperationKind.Index, "valid", valid.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "array", titleArray.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "fractional", fractional.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "vector", vector.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "binary", binary.RootElement.Clone()),
                .. wrong.Select(static (text, i) => new BulkDocumentOperation(DocumentOperationKind.Index, $"wrong-{i}", JsonDocument.Parse(text).RootElement.Clone()))
            ], Refresh: true))).Value!;

            Assert.True(response.Items[0].Accepted);
            Assert.Equal("multi_value_not_allowed", response.Items[1].Failure?.Code);
            Assert.Equal("schema_validation", response.Items[2].Failure?.Code);
            Assert.Equal("schema_validation", response.Items[3].Failure?.Code);
            Assert.Equal("schema_validation", response.Items[4].Failure?.Code);
            Assert.Equal(
                [.. Enumerable.Repeat("schema_validation", wrong.Length - 2), "invalid_document", "unknown_field"],
                wrong.Select((_, i) => response.Items[5 + i].Failure?.Code));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("_id", "standard")]
    [InlineData("content", "missing-analyser")]
    public async Task ReservedFieldsAndUnknownAnalysersAreRejected(string fieldName, string analyser)
    {
        string root = TemporaryRoot();
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest request = new(
                "invalid",
                new IndexSchema([new IndexFieldDefinition(fieldName, IndexFieldType.Text, true, true, Analyser: analyser)], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, null, null));
            Assert.Equal("invalid_schema", (await server.CreateAsync(request)).Failure?.Code);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData(IndexFieldType.Keyword, true)]
    [InlineData(IndexFieldType.Int64, true)]
    [InlineData(IndexFieldType.Text, false)]
    public async Task TermVectorsAreLimitedToIndexedTextFields(IndexFieldType type, bool indexed)
    {
        string root = TemporaryRoot();
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest request = new(
                "vectors",
                new IndexSchema([new IndexFieldDefinition("field", type, indexed, true, TermVectors: true)], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, null, null));
            Assert.Equal("invalid_schema", (await server.CreateAsync(request)).Failure?.Code);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task CustomAnalysisChainsAreBuiltFromRegisteredComponents()
    {
        string root = TemporaryRoot();
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Dictionary<string, AnalysisDefinition> analysis = new()
            {
                ["folded"] = new AnalysisDefinition("whitespace", ["html_strip"], ["lowercase", "accent_folding"])
            };
            CreateIndexRequest create = new(
                "custom",
                new IndexSchema([new IndexFieldDefinition("body", IndexFieldType.Text, true, true, Analyser: "folded")], analysis),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, "body", null));
            Assert.True((await server.CreateAsync(create)).IsSuccess);

            using JsonDocument document = JsonDocument.Parse("{\"body\":\"<b>Caf\u00e9</b> R\u00c9SUM\u00c9 hello-world\"}");
            Assert.True((await server.BulkAsync(new BulkDocumentsRequest("custom",
                [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Refresh: true))).IsSuccess);

            // Accent folding and lowercasing come from the chain; the whitespace tokeniser keeps "hello-world" whole and
            // the HTML is stripped. StandardAnalyser, which F1 silently substituted, would fail the first and third checks.
            foreach ((string term, int expected) in new[] { ("cafe", 1), ("resume", 1), ("hello-world", 1), ("hello", 0), ("b", 0) })
            {
                var result = await server.SearchAsync("custom", new Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.SearchRequest(
                    new Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.TermQueryDefinition("body", term)));
                Assert.True(expected == result.Value!.Hits.Count, $"term '{term}': expected {expected} hits, got {result.Value.Hits.Count}");
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("missing", "lowercase", "html_strip")]
    [InlineData("whitespace", "missing", "html_strip")]
    [InlineData("whitespace", "lowercase", "missing")]
    public async Task UnknownAnalysisComponentsAreRejected(string tokeniser, string tokenFilter, string characterFilter)
    {
        string root = TemporaryRoot();
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest request = new(
                "invalid",
                new IndexSchema(
                    [new IndexFieldDefinition("body", IndexFieldType.Text, true, true, Analyser: "chain")],
                    new Dictionary<string, AnalysisDefinition> { ["chain"] = new(tokeniser, [characterFilter], [tokenFilter]) }),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, null, null));
            var result = await server.CreateAsync(request);
            Assert.Equal("invalid_schema", result.Failure?.Code);
            Assert.Contains("missing", result.Failure!.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static string TemporaryRoot() => RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-schema-");
    private static void DeleteRoot(string root) { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

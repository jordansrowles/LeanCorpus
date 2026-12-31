using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;

namespace Rowles.LeanCorpus.Server.Abstractions.Tests;

[Area(TestArea.Server)]
public sealed class ContractArtefactTests
{
    [Fact]
    public void OpenApiContractIsVersionedAndContainsThePublicEndpoints()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Contracts", "OpenApi", "lean-corpus-server.community.v1.openapi.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));

        Assert.Equal("3.1.0", document.RootElement.GetProperty("openapi").GetString());
        // Every Community endpoint of the server and no other.
        Assert.Equal(
            ServerEndpointCatalog.All.Where(static endpoint => endpoint.Edition == ApiEdition.Community).Select(static endpoint => $"{endpoint.Method} {endpoint.Route}").Order(StringComparer.Ordinal),
            document.RootElement.GetProperty("paths").EnumerateObject()
                .SelectMany(static path => path.Value.EnumerateObject().Select(method => $"{method.Name.ToUpperInvariant()} {path.Name}")).Order(StringComparer.Ordinal));
        Assert.False(document.RootElement.GetProperty("paths").TryGetProperty("/v1/admin/snapshots/{id}:restore", out _));
        JsonElement schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.TryGetProperty("WriteToken", out _));
        Assert.Contains("ReadYourWrites", schemas.GetProperty("SearchRequest").GetProperty("properties").GetProperty("consistency").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains("LocalFsync", schemas.GetProperty("BulkDocumentsRequest").GetProperty("properties").GetProperty("durability").GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
    }

    [Theory]
    [InlineData("lean-corpus-server.v1.openapi.json")]
    [InlineData("lean-corpus-server.community.v1.openapi.json")]
    public void EveryOperationDeclaresTheProblemAnswer(string file)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contracts", "OpenApi", file)));

        Assert.All(document.RootElement.GetProperty("paths").EnumerateObject().SelectMany(static path => path.Value.EnumerateObject()), static operation =>
            Assert.Equal("#/components/responses/Failure", operation.Value.GetProperty("responses").GetProperty("default").GetProperty("$ref").GetString()));
        JsonElement components = document.RootElement.GetProperty("components");
        Assert.Equal("#/components/schemas/Problem", components.GetProperty("responses").GetProperty("Failure").GetProperty("content").GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString());
    }

    [Fact]
    public void ProtobufContractDeclaresTheCustomerServices()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Contracts", "Grpc", "lean-corpus-server.v1.proto");
        string contract = File.ReadAllText(path);

        var services = System.Text.RegularExpressions.Regex.Matches(contract, @"service (\w+) \{([^}]*)\}", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(5))
            .Select(static service => $"{service.Groups[1].Value}: {string.Join(' ', System.Text.RegularExpressions.Regex.Matches(service.Groups[2].Value, @"rpc (\w+)", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(5)).Select(static rpc => rpc.Groups[1].Value))}");
        Assert.Equal(
            [
                "SearchService: Search Explain Scan Count Suggest EvaluateRanking ValidateQuery OpenSession CloseSession",
                "DocumentService: BulkDocuments Ingest GetDocument MultiGet DeleteByQuery",
                "IndexService: ListIndexes CreateIndex DeleteIndex UpdateSettings GetSchema GetStatistics RefreshIndex CommitIndex ForceMerge CheckSchema UpdateSchema GetCapabilities ListAliases UpdateAliases Analyse",
                "OperationService: StartForceMerge StartBackup StartRestore StartCodecMigration StartReindex GetOperation ListOperations CancelOperation Watch ListBackups",
                "DiagnosticsService: GetSlowQueries GetSearchAnalytics GetTelemetryStatus SetTelemetry GetTelemetrySeries GetTelemetryTraces",
                "InspectionService: Inspect InspectTerms StreamTerms InspectPostings StreamPostings InspectDocument InspectCommit InspectFieldStatistics",
                "HealthService: GetHealth GetReadiness",
            ], services);
        Assert.Contains("message SearchRequest", contract, StringComparison.Ordinal);
        Assert.Contains("message BulkDocumentsRequest", contract, StringComparison.Ordinal);
        Assert.Contains("service InspectionService", contract, StringComparison.Ordinal);
        Assert.Contains("service DocumentService", contract, StringComparison.Ordinal);
        Assert.Contains("rpc Scan (ScanRequest) returns (stream ScanBatch);", contract, StringComparison.Ordinal);
        Assert.Contains("rpc Ingest (stream IngestBatch) returns (stream IngestAck);", contract, StringComparison.Ordinal);
        Assert.Contains("rpc ForceMerge (ForceMergeRequest) returns (MaintenanceResponse);", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonEnvelope", contract, StringComparison.Ordinal);
        // ADR-S009: typed queries and schema, JSON bytes for documents; no Struct (Int64 would pass through double).
        Assert.DoesNotContain("google.protobuf.Struct", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("google/protobuf/struct.proto", contract, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteAndReadContractShapesAgreeAcrossJsonOpenApiAndProtobuf()
    {
        string openApiPath = Path.Combine(AppContext.BaseDirectory, "Contracts", "OpenApi", "lean-corpus-server.community.v1.openapi.json");
        using JsonDocument openApi = JsonDocument.Parse(File.ReadAllText(openApiPath));
        JsonElement schemas = openApi.RootElement.GetProperty("components").GetProperty("schemas");

        JsonElement writeToken = schemas.GetProperty("WriteToken");
        Assert.Equal(["version", "indexId", "sequenceNumber"], writeToken.GetProperty("required").EnumerateArray().Select(value => value.GetString()!).ToArray());
        Assert.Equal("integer", writeToken.GetProperty("properties").GetProperty("version").GetProperty("type").GetString());
        Assert.Equal("integer", writeToken.GetProperty("properties").GetProperty("sequenceNumber").GetProperty("type").GetString());

        JsonElement durability = schemas.GetProperty("BulkDocumentsRequest").GetProperty("properties").GetProperty("durability");
        Assert.Equal("string", durability.GetProperty("type").GetString());
        Assert.Equal(Enum.GetNames<RequestedWriteDurability>(), durability.GetProperty("enum").EnumerateArray().Select(value => value.GetString()!).ToArray());

        JsonElement consistency = schemas.GetProperty("SearchRequest").GetProperty("properties").GetProperty("consistency");
        Assert.Equal("string", consistency.GetProperty("type").GetString());
        Assert.Equal(Enum.GetNames<RequestedConsistency>(), consistency.GetProperty("enum").EnumerateArray().Select(value => value.GetString()!).ToArray());
        Assert.Contains("query", schemas.GetProperty("SearchRequest").GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["queryString", "term", "boolean", "phrase", "prefix", "wildcard", "regexp", "spanNear", "vector"],
            schemas.GetProperty("SearchRequest").GetProperty("properties").GetProperty("query").GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray().Select(value => value.GetString()!).ToArray());

        BulkDocumentsRequest bulk = new("books", [new(DocumentOperationKind.Index, "one", JsonDocument.Parse("{}").RootElement.Clone())], Durability: RequestedWriteDurability.LocalFsync);
        using JsonDocument bulkJson = JsonDocument.Parse(JsonSerializer.Serialize(bulk, ServerJsonSerialiserContext.Default.BulkDocumentsRequest));
        Assert.Equal("LocalFsync", bulkJson.RootElement.GetProperty("durability").GetString());
        Assert.Equal("one", bulkJson.RootElement.GetProperty("operations")[0].GetProperty("documentId").GetString());

        SearchRequest search = new(new TermQueryDefinition("title", "value"), Consistency: RequestedConsistency.ReadYourWrites,
            ReadToken: new WriteToken(1, "physical", 7, null, null));
        using JsonDocument searchJson = JsonDocument.Parse(JsonSerializer.Serialize(search, ServerJsonSerialiserContext.Default.SearchRequest));
        Assert.Equal("term", searchJson.RootElement.GetProperty("query").GetProperty("kind").GetString());
        Assert.Equal("ReadYourWrites", searchJson.RootElement.GetProperty("consistency").GetString());
        Assert.Equal("physical", searchJson.RootElement.GetProperty("readToken").GetProperty("indexId").GetString());

        string protoPath = Path.Combine(AppContext.BaseDirectory, "Contracts", "Grpc", "lean-corpus-server.v1.proto");
        string proto = File.ReadAllText(protoPath);
        Assert.Contains("message WriteToken { int32 version = 1; string index_id = 2; int64 sequence_number = 3; optional int64 commit_generation = 4; optional int64 content_token = 5; }", proto, StringComparison.Ordinal);
        Assert.Contains("message BulkDocumentsRequest { string index_name = 1; repeated DocumentOperation operations = 2; bool refresh = 3; string idempotency_key = 4; WriteDurability durability = 5; }", proto, StringComparison.Ordinal);
        Assert.Contains("ReadConsistency consistency = 7;", proto, StringComparison.Ordinal);
        Assert.Contains("WriteToken read_token = 10;", proto, StringComparison.Ordinal);
        Assert.Contains("Query query = 2;", proto, StringComparison.Ordinal);
        Assert.Contains("bytes document_json = 3;", proto, StringComparison.Ordinal);

        // Every field of the four contracts, by name. In protobuf and in OpenAPI's address the search also has the name of the index.
        Assert.Equal(["indexName", .. Names<SearchRequest>()], ProtoFields("SearchRequest"));
        Assert.Equal(Names<BulkDocumentsRequest>(), ProtoFields("BulkDocumentsRequest"));
        Assert.Equal(Names<BulkDocumentOperation>(), ProtoFields("DocumentOperation"));
        Assert.Equal(Names<WriteToken>(), ProtoFields("WriteToken"));
        Assert.Equal(Names<SearchRequest>().Order(StringComparer.Ordinal), OpenApiFields("SearchRequest"));
        Assert.Equal(Names<BulkDocumentsRequest>().Order(StringComparer.Ordinal), OpenApiFields("BulkDocumentsRequest"));
        Assert.Equal(Names<WriteToken>().Order(StringComparer.Ordinal), OpenApiFields("WriteToken"));

        static string[] Names<T>() => [.. typeof(T).GetConstructors().MaxBy(static constructor => constructor.GetParameters().Length)!.GetParameters()
            .Select(static parameter => JsonNamingPolicy.CamelCase.ConvertName(parameter.Name!))];
        IEnumerable<string> OpenApiFields(string schema) => schemas.GetProperty(schema).GetProperty("properties").EnumerateObject().Select(static field => field.Name).Order(StringComparer.Ordinal);
        string[] ProtoFields(string message)
        {
            string body = proto[(proto.IndexOf($"message {message} {{", StringComparison.Ordinal) + message.Length + 10)..];
            var fields = System.Text.RegularExpressions.Regex.Matches(body[..body.IndexOf('}')], @"(\w+) = (\d+);", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(5));
            Assert.Equal(Enumerable.Range(1, fields.Count), fields.Select(static field => int.Parse(field.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)));
            // Values of any type are sent as JSON, which the name says.
            return [.. fields.Select(static field => string.Concat(field.Groups[1].Value.Replace("_json", "", StringComparison.Ordinal).Split('_').Select(static (part, i) => i == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..])))];
        }
    }

    [Fact]
    public void CommunityOpenApiPathsMatchTheEndpointCatalogue()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Contracts", "OpenApi", "lean-corpus-server.community.v1.openapi.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        HashSet<string> openApiRoutes = [];
        foreach (JsonProperty property in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            if (property.Name.StartsWith("/v1/", StringComparison.Ordinal))
            {
                foreach (JsonProperty method in property.Value.EnumerateObject())
                    openApiRoutes.Add($"{method.Name.ToUpperInvariant()} {property.Name}");
            }
        }

        HashSet<string> catalogueRoutes = ServerEndpointCatalog.All
            .Where(static endpoint => endpoint.Edition == ApiEdition.Community)
            .Select(static endpoint => $"{endpoint.Method} {endpoint.Route}")
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(catalogueRoutes.SetEquals(openApiRoutes), $"Community OpenAPI routes differ from the catalogue. Expected: {string.Join(", ", catalogueRoutes.Order())}; actual: {string.Join(", ", openApiRoutes.Order())}");
    }
}

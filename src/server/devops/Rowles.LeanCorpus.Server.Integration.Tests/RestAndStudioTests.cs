using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.DataForge;
using Rowles.DataForge.Workloads;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class RestAndStudioTests
{
    [Fact]
    public async Task DataForgeCorpusCanBeIndexedAndSearchedOverRest()
    {
        var profile = new LeanCorpusE2eProfile();
        var options = new DataForgeGenerationOptions(42, 256);
        var records = profile.Generate(options).ToArray();
        var contentHash = DataForgeMaterialiser.GenerateToStream(profile, options, Stream.Null).ContentSha256;
        var replay = $"DataForge leancorpus-e2e/v1 seed=42 count=256 content={contentHash}";
        Console.WriteLine(replay);

        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();
        using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/forge-e2e", new
        {
            indexName = "forge-e2e",
            schema = new
            {
                fields = new[]
                {
                    new { name = "title", type = 0, indexed = true, stored = true, multiValued = false, analyser = (string?)"standard" },
                    new { name = "body", type = 0, indexed = true, stored = true, multiValued = false, analyser = (string?)"standard" },
                    new { name = "category", type = 1, indexed = true, stored = true, multiValued = false, analyser = (string?)null },
                    new { name = "year", type = 2, indexed = true, stored = true, multiValued = false, analyser = (string?)null },
                    new { name = "price", type = 3, indexed = true, stored = true, multiValued = false, analyser = (string?)null },
                    new { name = "active", type = 4, indexed = true, stored = true, multiValued = false, analyser = (string?)null }
                },
                analysis = new Dictionary<string, object>()
            },
            topology = new { shardCount = 1, replicaCount = 0 },
            settings = new { refreshInterval = (string?)null, commitInterval = (string?)null, defaultField = "body", maximumQueryClauses = (int?)null }
        })) { }

        var operations = records.Select(static record => new
        {
            kind = 0,
            documentId = record.Id,
            document = new
            {
                title = record.Title,
                body = record.Body,
                category = record.Category,
                year = record.Year,
                price = record.PriceMinor / 100d,
                active = record.Active
            }
        }).ToArray();
        foreach (var batch in operations.Chunk(100))
        {
            using JsonDocument indexed = await SendSuccessAsync(client, HttpMethod.Post,
                "/v1/indices/forge-e2e/documents:bulk", new { indexName = "forge-e2e", operations = batch, refresh = true });
            JsonElement items = indexed.RootElement.GetProperty("value").GetProperty("items");
            Assert.True(items.GetArrayLength() == batch.Length &&
                items.EnumerateArray().All(static item => item.GetProperty("accepted").GetBoolean()),
                $"{replay}: a bulk batch did not accept all its records.");
        }

        using (JsonDocument exact = await SearchAsync(new { query = new { kind = "queryString", text = "forgeexactanchor", defaultField = "body" }, size = 10 }))
            Assert.True(HitIds(exact).SequenceEqual(["e2e-exact"]), $"{replay}: exact anchor search did not return only e2e-exact.");

        using (JsonDocument phrase = await SearchAsync(new { query = new { kind = "queryString", text = "\"deterministic corpus replay\"", defaultField = "body" }, size = 20 }))
            Assert.True(HitIds(phrase).Contains("e2e-phrase", StringComparer.Ordinal), $"{replay}: phrase query did not include e2e-phrase.");

        using (JsonDocument filtered = await SearchAsync(new { query = new { kind = "term", field = "category", value = "scenario-filter" }, size = 10 }))
            Assert.True(HitIds(filtered).SequenceEqual(["e2e-filter"]), $"{replay}: keyword term query did not return e2e-filter.");

        using (JsonDocument unicode = await SearchAsync(new { query = new { kind = "term", field = "category", value = "scenario-unicode" }, size = 10, includeDocuments = true }))
        {
            var hit = Assert.Single(unicode.RootElement.GetProperty("value").GetProperty("hits").EnumerateArray());
            Assert.True(hit.GetProperty("documentId").GetString() == "e2e-unicode" &&
                hit.GetProperty("document").GetProperty("body").GetString() == "café naïve Ελληνικά 日本語 العربية",
                $"{replay}: stored Unicode document did not round trip.");
        }

        using (JsonDocument faceted = await SearchAsync(new
        {
            query = new { kind = "wildcard", field = "category", pattern = "*" },
            size = 10,
            facets = new[] { new { name = "categories", field = "category", kind = 0, size = 64 } }
        }))
        {
            var categories = faceted.RootElement.GetProperty("value").GetProperty("facets")[0]
                .GetProperty("buckets").EnumerateArray()
                .Select(static bucket => bucket.GetProperty("key").GetString()).ToHashSet(StringComparer.Ordinal);
            Assert.True(new[] { "scenario-exact", "scenario-phrase", "scenario-filter", "scenario-unicode", "scenario-long" }
                .All(categories.Contains), $"{replay}: category facet omitted a reserved scenario.");
        }

        Task<JsonDocument> SearchAsync(object request) =>
            SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/forge-e2e/search", request);

        static string[] HitIds(JsonDocument response) => response.RootElement.GetProperty("value").GetProperty("hits")
            .EnumerateArray().Select(static hit => hit.GetProperty("documentId").GetString()!).ToArray();
    }

    [Fact]
    public async Task CommunityRestScenarioIsComplete()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();

        using JsonDocument health = await GetSuccessAsync(client, "/v1/health");
        Assert.True(health.RootElement.GetProperty("value").GetProperty("isHealthy").GetBoolean());
        using JsonDocument readiness = await GetSuccessAsync(client, "/v1/ready");
        Assert.True(readiness.RootElement.GetProperty("value").GetProperty("isReady").GetBoolean());

        object create = CreateIndexPayload("books");
        using JsonDocument created = await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/books", create);
        string indexId = created.RootElement.GetProperty("value").GetProperty("indexId").GetString()!;
        Assert.DoesNotContain("books", indexId, StringComparison.OrdinalIgnoreCase);

        HttpResponseMessage duplicate = await client.PutAsJsonAsync("/v1/indices/books", create);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        object bulk = new
        {
            indexName = "books",
            operations = new[] { new { kind = 0, documentId = "one", document = new { title = "Practical search", isbn = "978-1" } } },
            refresh = true,
            idempotencyKey = "write-1"
        };
        using JsonDocument indexed = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/books/documents:bulk", bulk);
        Assert.True(indexed.RootElement.GetProperty("value").GetProperty("items")[0].GetProperty("accepted").GetBoolean());
        JsonElement writeToken = indexed.RootElement.GetProperty("value").GetProperty("writeToken").Clone();
        Assert.Equal(indexId, writeToken.GetProperty("indexId").GetString());

        object search = new
        {
            query = new { kind = "term", field = "isbn", value = "978-1" },
            size = 10,
            includeDocuments = true,
            consistency = "ReadYourWrites",
            readToken = writeToken
        };
        using JsonDocument searched = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/books/search", search);
        Assert.Equal("one", searched.RootElement.GetProperty("value").GetProperty("hits")[0].GetProperty("documentId").GetString());
        Assert.True(searched.RootElement.GetProperty("value").GetProperty("timing").GetProperty("tookMilliseconds").GetInt64() >= 0);

        using JsonDocument explained = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/books/explain", new { documentId = "one", query = new { kind = "term", field = "isbn", value = "978-1" } });
        Assert.True(explained.RootElement.GetProperty("value").GetProperty("isMatch").GetBoolean());

        using JsonDocument unsupportedExplain = await SendFailureAsync(client, HttpMethod.Post, "/v1/indices/books/explain",
            new { documentId = "one", query = new { kind = "phrase", field = "title", terms = new[] { "practical", "search" } } }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("explain_not_supported", unsupportedExplain.RootElement.GetProperty("code").GetString());

        using JsonDocument unsupportedDurability = await SendFailureAsync(client, HttpMethod.Post, "/v1/indices/books/documents:bulk", new
        {
            indexName = "books",
            operations = new[] { new { kind = 0, documentId = "two", document = new { title = "Second", isbn = "978-2" } } },
            durability = "Quorum"
        }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("durability_not_supported", unsupportedDurability.RootElement.GetProperty("code").GetString());

        using JsonDocument unsupportedConsistency = await SendFailureAsync(client, HttpMethod.Post, "/v1/indices/books/search", new
        {
            query = new { kind = "term", field = "isbn", value = "978-1" },
            consistency = "Replica"
        }, HttpStatusCode.ServiceUnavailable);
        Assert.Equal("consistency_unavailable", unsupportedConsistency.RootElement.GetProperty("code").GetString());

        using JsonDocument unsupportedInspection = await SendFailureAsync(client, HttpMethod.Get, "/v1/indices/books/inspection/vectorgraph", null, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("inspection_not_supported", unsupportedInspection.RootElement.GetProperty("code").GetString());

        foreach (string endpoint in new[] { "schema", "stats", "inspection/fields", "inspection/segments", "inspection/documents", "inspection/storage" })
            using (await GetSuccessAsync(client, $"/v1/indices/books/{endpoint}")) { }

        string settingsToken = ConfirmationTokens.Create("update-settings", "books");
        using HttpRequestMessage settingsRequest = new(HttpMethod.Patch, "/v1/indices/books/settings")
        {
            Content = JsonContent.Create(new { indexName = "books", settings = new { refreshInterval = "00:00:01", commitInterval = "00:00:05", defaultField = "title", maximumQueryClauses = 128 } })
        };
        settingsRequest.Headers.Add("X-LeanCorpus-Confirm", settingsToken);
        using HttpResponseMessage settingsResponse = await client.SendAsync(settingsRequest);
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync("/v1/indices/books")).StatusCode);
        using HttpRequestMessage deleteRequest = new(HttpMethod.Delete, "/v1/indices/books");
        deleteRequest.Headers.Add("X-LeanCorpus-Confirm", ConfirmationTokens.Create("delete-index", "books"));
        using HttpResponseMessage deleted = await client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
    }

    [Fact]
    public async Task CommittedDocumentsSurviveAHostRestart()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-restart-");
        try
        {
            await using (ServerHostScope first = await ServerHostScope.StartAsync(HttpProtocols.Http1, root, deleteRoot: false))
            using (HttpClient client = first.CreateHttpClient())
            {
                using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/books", CreateIndexPayload("books"))) { }
                using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/books/documents:bulk", new
                {
                    indexName = "books",
                    operations = new[] { new { kind = 0, documentId = "one", document = new { title = "Restart proof", isbn = "one" } } },
                    refresh = true
                })) { }
            }

            await using ServerHostScope second = await ServerHostScope.StartAsync(HttpProtocols.Http1, root, deleteRoot: false);
            using HttpClient restarted = second.CreateHttpClient();
            using JsonDocument search = await SendSuccessAsync(restarted, HttpMethod.Post, "/v1/indices/books/search", new { query = new { kind = "term", field = "isbn", value = "one" } });
            Assert.Equal("one", search.RootElement.GetProperty("value").GetProperty("hits")[0].GetProperty("documentId").GetString());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static object CreateIndexPayload(string name) => new
    {
        indexName = name,
        schema = new
        {
            fields = new[]
            {
                new { name = "title", type = 0, indexed = true, stored = true, multiValued = false, analyser = (string?)"standard" },
                new { name = "isbn", type = 1, indexed = true, stored = true, multiValued = false, analyser = (string?)null }
            },
            analysis = new Dictionary<string, object>()
        },
        topology = new { shardCount = 1, replicaCount = 0 },
        settings = new { refreshInterval = (string?)null, commitInterval = (string?)null, defaultField = "title", maximumQueryClauses = (int?)null }
    };

    [Fact]
    public async Task FieldTypesCapabilitiesAndSchemaChangesWorkOverRest()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();

        using JsonDocument capabilities = await GetSuccessAsync(client, "/v1/capabilities");
        JsonElement value = capabilities.RootElement.GetProperty("value");
        Assert.Contains(value.GetProperty("similarities").EnumerateArray(), item => item.GetString() == "bm25l");
        Assert.True(value.GetProperty("limits").GetProperty("MaximumGeoShapePoints").GetInt64() > 0);

        var schema = new
        {
            fields = new object[]
            {
                new { name = "name", type = 1, indexed = true, stored = true, normaliser = "lowercase" },
                new { name = "location", type = 8, indexed = true, stored = true },
                new { name = "client", type = 10, indexed = true, stored = true },
            },
            analysis = new Dictionary<string, object>(),
        };
        using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/places", new
        {
            indexName = "places",
            schema,
            topology = new { shardCount = 1, replicaCount = 0 },
            settings = new { },
        })) { }
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/places/documents:bulk", new
        {
            indexName = "places",
            refresh = true,
            operations = new object[]
            {
                new { kind = 0, documentId = "london", document = new { name = "London", location = new { lat = 51.5074, lon = -0.1278 }, client = "192.0.2.1" } },
                new { kind = 0, documentId = "paris", document = new { name = "Paris", location = new { lat = 48.8566, lon = 2.3522 }, client = "192.0.2.9" } },
            },
        })) { }

        using JsonDocument near = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/places/search", new
        {
            query = new { kind = "geoDistance", field = "location", latitude = 51.5, longitude = -0.12, distanceMetres = 50_000 },
        });
        Assert.Equal("london", Assert.Single(near.RootElement.GetProperty("value").GetProperty("hits").EnumerateArray()).GetProperty("documentId").GetString());
        using JsonDocument named = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/places/search", new
        {
            query = new { kind = "range", field = "client", from = "192.0.2.5" },
        });
        Assert.Equal("paris", Assert.Single(named.RootElement.GetProperty("value").GetProperty("hits").EnumerateArray()).GetProperty("documentId").GetString());

        using JsonDocument described = await GetSuccessAsync(client, "/v1/indices/places/schema");
        Assert.False(described.RootElement.GetProperty("value").GetProperty("capabilities").GetProperty("location").GetProperty("sortable").GetBoolean());

        var extended = new
        {
            schema = new
            {
                fields = new object[]
                {
                    new { name = "name", type = 1, indexed = true, stored = true, normaliser = "lowercase" },
                    new { name = "location", type = 8, indexed = true, stored = true },
                    new { name = "client", type = 10, indexed = true, stored = true },
                    new { name = "rating", type = 3, indexed = true, stored = true },
                },
                analysis = new Dictionary<string, object>(),
            },
        };
        using JsonDocument check = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/places/schema:check", extended);
        Assert.True(check.RootElement.GetProperty("value").GetProperty("compatible").GetBoolean());
        using (await SendFailureAsync(client, HttpMethod.Put, "/v1/indices/places/schema", extended, HttpStatusCode.BadRequest)) { }
        using HttpRequestMessage apply = new(HttpMethod.Put, "/v1/indices/places/schema") { Content = JsonContent.Create(extended) };
        apply.Headers.Add("X-LeanCorpus-Confirm", ConfirmationTokens.Create("update-schema", "places"));
        using JsonDocument applied = await ReadSuccessAsync(await client.SendAsync(apply));
        Assert.True(applied.RootElement.GetProperty("value").GetProperty("applied").GetBoolean());

        var breaking = new { schema = new { fields = new object[] { new { name = "name", type = 0, indexed = true, stored = true } }, analysis = new Dictionary<string, object>() } };
        using HttpRequestMessage refuse = new(HttpMethod.Put, "/v1/indices/places/schema") { Content = JsonContent.Create(breaking) };
        refuse.Headers.Add("X-LeanCorpus-Confirm", ConfirmationTokens.Create("update-schema", "places"));
        using HttpResponseMessage refused = await client.SendAsync(refuse);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task AggregationsSessionsCountAndValidationWorkOverRest()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();
        using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/shop", new
        {
            indexName = "shop",
            schema = new
            {
                fields = new object[]
                {
                    new { name = "title", type = 0, indexed = true, stored = true },
                    new { name = "brand", type = 1, indexed = true, stored = true },
                    new { name = "price", type = 3, indexed = true, stored = true },
                },
                analysis = new Dictionary<string, object>(),
            },
            topology = new { shardCount = 1, replicaCount = 0 },
            settings = new { },
        })) { }
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/documents:bulk", new
        {
            indexName = "shop",
            refresh = true,
            operations = new object[]
            {
                new { kind = 0, documentId = "a", document = new { title = "Red running shoes", brand = "swift", price = 60 } },
                new { kind = 0, documentId = "b", document = new { title = "Trail running shoes", brand = "peak", price = 120 } },
            },
        })) { }

        using JsonDocument searched = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/search", new
        {
            query = new { kind = "match", field = "title", text = "shoes" },
            facets = new[] { new { name = "prices", field = "price", kind = 1, ranges = new object[] { new { key = "low", to = 100 }, new { key = "high", from = 100 } } } },
            aggregations = new[] { new { name = "price", field = "price", kind = 0 } },
            highlight = new { fields = new[] { "title" } },
        });
        JsonElement value = searched.RootElement.GetProperty("value");
        Assert.Equal([1, 1], value.GetProperty("facets")[0].GetProperty("buckets").EnumerateArray().Select(bucket => bucket.GetProperty("count").GetInt32()));
        Assert.Equal(180, value.GetProperty("aggregations")[0].GetProperty("sum").GetDouble());
        Assert.Contains("<em>shoes</em>", value.GetProperty("hits")[0].GetProperty("highlights").GetProperty("title")[0].GetString(), StringComparison.OrdinalIgnoreCase);

        using JsonDocument opened = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/sessions", new { });
        string sessionId = opened.RootElement.GetProperty("value").GetProperty("sessionId").GetString()!;
        using JsonDocument counted = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/count", new { query = new { kind = "matchAll" }, sessionId });
        Assert.Equal(2, counted.RootElement.GetProperty("value").GetProperty("count").GetInt64());
        using JsonDocument validated = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/query:validate", new { query = new { kind = "term", field = "brand", value = "peak" } });
        Assert.Equal("brand:peak", validated.RootElement.GetProperty("value").GetProperty("description").GetString());

        using (await SendSuccessAsync(client, HttpMethod.Delete, $"/v1/indices/shop/sessions/{sessionId}", new { })) { }
        using (await SendFailureAsync(client, HttpMethod.Delete, $"/v1/indices/shop/sessions/{sessionId}", null, HttpStatusCode.NotFound)) { }
        using (await SendFailureAsync(client, HttpMethod.Post, "/v1/indices/shop/search", new
        {
            query = new { kind = "matchAll" },
            aggregations = new[] { new { name = "bad", field = "title", kind = 0 } },
        }, HttpStatusCode.BadRequest)) { }
    }

    [Fact]
    public async Task OperationsStartAndCanBePolledOverRest()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();
        using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/shop", new
        {
            indexName = "shop",
            schema = new { fields = new object[] { new { name = "brand", type = 1, indexed = true, stored = true } }, analysis = new Dictionary<string, object>() },
            topology = new { shardCount = 1, replicaCount = 0 },
            settings = new { },
        })) { }
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/documents:bulk", new
        {
            indexName = "shop",
            refresh = true,
            operations = new object[] { new { kind = 0, documentId = "a", document = new { brand = "swift" } } },
        })) { }

        string merge = await StartAsync(client, "/v1/indices/shop/operations:force-merge", new { maxSegments = 1 });
        Assert.Equal("Succeeded", await PollAsync(client, merge));
        string plan = await StartAsync(client, "/v1/indices/shop/operations:codec-migration", new { dryRun = true });
        Assert.Equal("Succeeded", await PollAsync(client, plan));
        string backup = await StartAsync(client, "/v1/indices/shop/operations:backup", new { backupName = "rest-backup" });
        Assert.Equal("Succeeded", await PollAsync(client, backup));
        using (JsonDocument backups = await GetSuccessAsync(client, "/v1/backups"))
            Assert.Equal("rest-backup", backups.RootElement.GetProperty("value")[0].GetProperty("name").GetString());
        string restore = await StartAsync(client, "/v1/backups/rest-backup:restore", new { indexName = "shop-copy" });
        Assert.Equal("Succeeded", await PollAsync(client, restore));
        string reindex = await StartAsync(client, "/v1/operations:reindex", new { sourceIndex = "shop", destinationIndex = "shop-copy", batchSize = 10 });
        Assert.Equal("Succeeded", await PollAsync(client, reindex));

        using (JsonDocument listed = await GetSuccessAsync(client, "/v1/operations"))
            Assert.Equal(5, listed.RootElement.GetProperty("value").GetArrayLength());
        using (JsonDocument cancelled = await SendSuccessAsync(client, HttpMethod.Post, $"/v1/operations/{merge}:cancel", new { }))
            Assert.Equal("Succeeded", cancelled.RootElement.GetProperty("value").GetProperty("state").GetString());
        using (await SendFailureAsync(client, HttpMethod.Get, "/v1/operations/missing", null, HttpStatusCode.NotFound)) { }
        using (await SendFailureAsync(client, HttpMethod.Post, "/v1/indices/shop/operations:backup", new { backupName = "rest-backup" }, HttpStatusCode.Conflict)) { }

        using (JsonDocument aliased = await SendSuccessAsync(client, HttpMethod.Post, "/v1/aliases", new { actions = new object[] { new { kind = "Add", alias = "live", indexName = "shop" } } }))
            Assert.Equal("shop", aliased.RootElement.GetProperty("value").GetProperty("aliases")[0].GetProperty("indexName").GetString());
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/aliases", new { actions = new object[] { new { kind = "Remove", alias = "live", indexName = "shop" }, new { kind = "Add", alias = "live", indexName = "shop-copy" } } })) { }
        using (JsonDocument listedAliases = await GetSuccessAsync(client, "/v1/aliases"))
            Assert.Equal("shop-copy", listedAliases.RootElement.GetProperty("value").GetProperty("aliases")[0].GetProperty("indexName").GetString());
        using (await SendFailureAsync(client, HttpMethod.Post, "/v1/aliases", new { actions = new object[] { new { kind = "Add", alias = "shop", indexName = "shop-copy" } } }, HttpStatusCode.Conflict)) { }

        using (JsonDocument analytics = await GetSuccessAsync(client, "/v1/indices/live/analytics"))
            Assert.Equal("shop-copy", analytics.RootElement.GetProperty("value").GetProperty("indexName").GetString());
        using (JsonDocument slow = await GetSuccessAsync(client, "/v1/diagnostics/slow-queries"))
            Assert.Equal(JsonValueKind.Array, slow.RootElement.GetProperty("value").GetProperty("entries").ValueKind);
    }

    private static async Task<string> StartAsync(HttpClient client, string path, object body)
    {
        using JsonDocument started = await SendSuccessAsync(client, HttpMethod.Post, path, body);
        return started.RootElement.GetProperty("value").GetProperty("operationId").GetString()!;
    }

    private static async Task<string> PollAsync(HttpClient client, string operationId)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            using JsonDocument status = await GetSuccessAsync(client, $"/v1/operations/{operationId}");
            string state = status.RootElement.GetProperty("value").GetProperty("state").GetString()!;
            if (state is "Succeeded" or "Failed" or "Cancelled")
                return state;
            Assert.True(DateTime.UtcNow < deadline, $"Operation {operationId} is still {state}.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task GetMultiGetAndDeleteByQueryWorkOverRest()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();
        using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/shop", new
        {
            indexName = "shop",
            schema = new { fields = new object[] { new { name = "brand", type = 1, indexed = true, stored = true } }, analysis = new Dictionary<string, object>() },
            topology = new { shardCount = 1, replicaCount = 0 },
            settings = new { },
        })) { }
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/documents:bulk", new
        {
            indexName = "shop",
            refresh = true,
            operations = new object[]
            {
                new { kind = 0, documentId = "a", document = new { brand = "swift" } },
                new { kind = 0, documentId = "b", document = new { brand = "peak" } },
                new { kind = 0, documentId = "c", document = new { brand = "peak" } },
            },
        })) { }

        using (JsonDocument got = await GetSuccessAsync(client, "/v1/indices/shop/documents/a"))
            Assert.Equal("swift", got.RootElement.GetProperty("value").GetProperty("document").GetProperty("brand").GetString());
        using (await SendFailureAsync(client, HttpMethod.Get, "/v1/indices/shop/documents/zzz", null, HttpStatusCode.NotFound)) { }
        using (JsonDocument many = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/documents:mget", new { documentIds = new[] { "c", "zzz" } }))
            Assert.Equal([true, false], many.RootElement.GetProperty("value").GetProperty("documents").EnumerateArray().Select(document => document.GetProperty("found").GetBoolean()));
        using (JsonDocument deleted = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/documents:delete-by-query", new { query = new { kind = "term", field = "brand", value = "peak" }, refresh = true }))
            Assert.Equal(2, deleted.RootElement.GetProperty("value").GetProperty("deleted").GetInt32());
        using (JsonDocument counted = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/count", new { query = new { kind = "matchAll" } }))
            Assert.Equal(1, counted.RootElement.GetProperty("value").GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task AnalyseAndTypedInspectionWorkOverRest()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = host.CreateHttpClient();
        using (await SendSuccessAsync(client, HttpMethod.Put, "/v1/indices/shop", new
        {
            indexName = "shop",
            schema = new
            {
                fields = new object[] { new { name = "title", type = 0, indexed = true, stored = true } },
                analysis = new Dictionary<string, object>(),
            },
            topology = new { shardCount = 1, replicaCount = 0 },
            settings = new { },
        })) { }
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/documents:bulk", new
        {
            indexName = "shop",
            refresh = true,
            operations = new object[]
            {
                new { kind = 0, documentId = "a", document = new { title = "Red running shoes" } },
                new { kind = 0, documentId = "b", document = new { title = "Trail running shoes" } },
            },
        })) { }
        using (await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/commit", new { })) { }

        using JsonDocument analysed = await SendSuccessAsync(client, HttpMethod.Post, "/v1/analyse", new
        {
            text = "Quick FOX",
            definition = new { tokeniser = "whitespace", characterFilters = Array.Empty<string>(), tokenFilters = new[] { "lowercase" } },
            includeStages = true,
        });
        JsonElement analysis = analysed.RootElement.GetProperty("value");
        Assert.Equal(["quick", "fox"], analysis.GetProperty("tokens").EnumerateArray().Select(token => token.GetProperty("term").GetString()));
        Assert.Equal(2, analysis.GetProperty("stages").GetArrayLength());
        using (JsonDocument indexAnalysed = await SendSuccessAsync(client, HttpMethod.Post, "/v1/indices/shop/analyse", new { text = "Running", field = "title" }))
            Assert.Equal("running", indexAnalysed.RootElement.GetProperty("value").GetProperty("tokens")[0].GetProperty("term").GetString());

        using JsonDocument terms = await GetSuccessAsync(client, "/v1/indices/shop/inspection/terms?field=title&prefix=r&limit=1");
        JsonElement termPage = terms.RootElement.GetProperty("value");
        Assert.Equal("red", termPage.GetProperty("terms")[0].GetProperty("term").GetString());
        Assert.Equal("red", termPage.GetProperty("nextAfter").GetString());
        using (JsonDocument rest = await GetSuccessAsync(client, "/v1/indices/shop/inspection/terms?field=title&prefix=r&after=red"))
            Assert.Equal("running", rest.RootElement.GetProperty("value").GetProperty("terms")[0].GetProperty("term").GetString());
        using (JsonDocument postings = await GetSuccessAsync(client, "/v1/indices/shop/inspection/postings?field=title&term=shoes&positions=false"))
            Assert.Equal(2, postings.RootElement.GetProperty("value").GetProperty("postings").GetArrayLength());
        using (JsonDocument document = await GetSuccessAsync(client, "/v1/indices/shop/inspection/documents/a"))
            Assert.Equal("a", document.RootElement.GetProperty("value").GetProperty("documentId").GetString());
        using (JsonDocument commit = await GetSuccessAsync(client, "/v1/indices/shop/inspection/commit"))
            Assert.Equal(2, commit.RootElement.GetProperty("value").GetProperty("liveDocumentCount").GetInt32());
        using (await GetSuccessAsync(client, "/v1/indices/shop/inspection/field-statistics")) { }

        using (await SendFailureAsync(client, HttpMethod.Get, "/v1/indices/shop/inspection/terms?field=nope", null, HttpStatusCode.BadRequest)) { }
        using (await SendFailureAsync(client, HttpMethod.Get, "/v1/indices/shop/inspection/documents/zzz", null, HttpStatusCode.NotFound)) { }
        using (await SendFailureAsync(client, HttpMethod.Post, "/v1/analyse", new { text = "x", field = "title" }, HttpStatusCode.BadRequest)) { }
    }

    private static async Task<JsonDocument> GetSuccessAsync(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(path);
        return await ReadSuccessAsync(response);
    }

    private static async Task<JsonDocument> SendSuccessAsync(HttpClient client, HttpMethod method, string path, object value)
    {
        using HttpRequestMessage request = new(method, path) { Content = JsonContent.Create(value) };
        using HttpResponseMessage response = await client.SendAsync(request);
        return await ReadSuccessAsync(response);
    }

    private static async Task<JsonDocument> SendFailureAsync(HttpClient client, HttpMethod method, string path, object? value, HttpStatusCode expectedStatus)
    {
        using HttpRequestMessage request = new(method, path);
        if (value is not null)
            request.Content = JsonContent.Create(value);
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("X-API-Version").Single());
        Assert.False(string.IsNullOrWhiteSpace(response.Headers.GetValues("X-Request-ID").Single()));
        JsonDocument document = JsonDocument.Parse(body);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((int)expectedStatus, document.RootElement.GetProperty("status").GetInt32());
        return document;
    }

    private static async Task<JsonDocument> ReadSuccessAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.Equal("1", response.Headers.GetValues("X-API-Version").Single());
        Assert.False(string.IsNullOrWhiteSpace(response.Headers.GetValues("X-Request-ID").Single()));
        JsonDocument document = JsonDocument.Parse(body);
        Assert.True(document.RootElement.GetProperty("isSuccess").GetBoolean());
        return document;
    }
}

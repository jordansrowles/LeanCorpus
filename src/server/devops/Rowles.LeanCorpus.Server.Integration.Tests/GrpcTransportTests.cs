using Rowles.LeanCorpus.Server.Grpc.Services;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.LeanCorpus.Server.Client;
using Rowles.LeanCorpus.Grpc.V1;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class GrpcTransportTests
{
    private static CreateIndexRequest BooksIndex(string name = "books") => new()
    {
        IndexName = name,
        Schema = new IndexSchema
        {
            Fields =
            {
                new FieldDefinition { Name = "title", Type = FieldType.Text, Indexed = true, Stored = true, Analyser = "standard" },
                new FieldDefinition { Name = "isbn", Type = FieldType.Keyword, Indexed = true, Stored = true },
                new FieldDefinition { Name = "serial", Type = FieldType.Int64, Indexed = true, Stored = true },
            },
        },
        Settings = new IndexSettings { DefaultField = "title" },
    };

    private static DocumentOperation Book(int number, string title = "Streaming book") =>
        DocumentJson.Index($"book-{number:D4}", $$"""{"title":"{{title}} {{number}}","isbn":"isbn-{{number}}","serial":{{number}}}""");

    private static async Task IndexBooksAsync(LeanCorpusClient client, int from, int count, string index = "books")
    {
        // The test host accepts at most 100 operations per bulk request.
        for (int offset = 0; offset < count; offset += 100)
        {
            BulkDocumentsRequest bulk = new() { IndexName = index, Refresh = offset + 100 >= count };
            for (int i = from + offset; i < from + Math.Min(count, offset + 100); i++)
                bulk.Operations.Add(Book(i));
            BulkDocumentsResponse response = await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);
            Assert.All(response.Items, item => Assert.True(item.Accepted, item.Failure?.Message));
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LeanCorpusFailure Failure(RpcException exception) => LeanCorpusFailure.FromException(exception);

    [Fact]
    public async Task TypedGrpcServicesExecuteTheCommunityScenario()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();

        HealthResponse health = await client.Health.GetHealthAsync(new Empty(), cancellationToken: Ct);
        Assert.True(health.IsHealthy);
        Assert.Equal("1", health.Metadata.ApiVersion);

        IndexMutationResponse created = await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        Assert.Equal("books", created.Index.IndexName);

        BulkDocumentsRequest bulk = new() { IndexName = "books", Refresh = true, IdempotencyKey = "grpc-write", Durability = WriteDurability.LocalFsync };
        bulk.Operations.Add(DocumentJson.Index("one", """{"title":"Typed transport","isbn":"grpc-1","serial":1}"""));
        BulkDocumentsResponse indexed = await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);
        Assert.True(indexed.Items[0].Accepted);
        Assert.Equal(created.Index.IndexId, indexed.WriteToken.IndexId);

        HealthResponse indexedHealth = await client.Health.GetHealthAsync(new Empty(), cancellationToken: Ct);
        Assert.Equal("healthy", indexedHealth.Status);
        IndexHealthSummary indexedHealthIndex = Assert.Single(indexedHealth.Indices);
        Assert.True(indexedHealthIndex.VisibleGeneration > 0);
        Assert.Equal(indexedHealthIndex.VisibleGeneration, indexedHealthIndex.DurableGeneration);

        SearchRequest request = new()
        {
            IndexName = "books",
            Query = Queries.Term("isbn", "grpc-1"),
            Size = 10,
            Consistency = ReadConsistency.ReadYourWrites,
            ReadToken = indexed.WriteToken,
        };
        SearchResponse result = await client.Search.SearchAsync(request, cancellationToken: Ct);
        SearchHit hit = Assert.Single(result.Hits);
        Assert.Equal("one", hit.DocumentId);
        Assert.Contains("Typed transport", DocumentJson.ToJson(hit.DocumentJson), StringComparison.Ordinal);

        SearchResponse parsed = await client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = Queries.QueryString("typed AND transport") }, cancellationToken: Ct);
        Assert.Equal(1, parsed.TotalHits);
        SearchResponse combined = await client.Search.SearchAsync(new SearchRequest
        {
            IndexName = "books",
            Query = Queries.Boolean(must: [Queries.Prefix("isbn", "grpc")], mustNot: [Queries.Term("isbn", "grpc-2")]),
        }, cancellationToken: Ct);
        Assert.Equal(1, combined.TotalHits);

        ExplainResponse explanation = await client.Search.ExplainAsync(new ExplainRequest { IndexName = "books", DocumentId = "one", Query = request.Query }, cancellationToken: Ct);
        Assert.True(explanation.Explanation.IsMatch);

        RpcException unsupportedExplain = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.Search.ExplainAsync(new ExplainRequest { IndexName = "books", DocumentId = "one", Query = Queries.Phrase("title", ["typed", "transport"]) }, cancellationToken: Ct));
        Assert.Equal(StatusCode.Unimplemented, unsupportedExplain.StatusCode);
        Assert.Equal("explain_not_supported", Failure(unsupportedExplain).Code);
        Assert.False(string.IsNullOrEmpty(Failure(unsupportedExplain).RequestId));

        BulkDocumentsRequest quorum = new() { IndexName = "books", Durability = WriteDurability.Quorum };
        quorum.Operations.Add(DocumentJson.Index("two", """{"title":"Second","isbn":"grpc-2","serial":2}"""));
        RpcException durability = await Assert.ThrowsAsync<RpcException>(async () => await client.Documents.BulkDocumentsAsync(quorum, cancellationToken: Ct));
        Assert.Equal("durability_not_supported", Failure(durability).Code);

        RpcException consistency = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = request.Query, Consistency = ReadConsistency.Replica }, cancellationToken: Ct));
        Assert.Equal(StatusCode.Unavailable, consistency.StatusCode);
        Assert.Equal("consistency_unavailable", Failure(consistency).Code);

        RpcException missing = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.Search.SearchAsync(new SearchRequest { IndexName = "absent", Query = request.Query }, cancellationToken: Ct));
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);
        Assert.Equal("index_not_found", Failure(missing).Code);

        RpcException noQuery = await Assert.ThrowsAsync<RpcException>(async () => await client.Search.SearchAsync(new SearchRequest { IndexName = "books" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, noQuery.StatusCode);

        RpcException terms = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.Inspection.InspectAsync(new InspectionRequest { IndexName = "books", Resource = "Terms", Limit = 10 }, cancellationToken: Ct));
        Assert.Equal("inspection_not_supported", Failure(terms).Code);

        IndexSchemaResponse schema = await client.Indices.GetSchemaAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct);
        Assert.Equal(FieldType.Int64, schema.Schema.Fields.Single(field => field.Name == "serial").Type);
        Assert.Equal("title", schema.Settings.DefaultField);
        IndexStatisticsResponse statistics = await client.Indices.GetStatisticsAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct);
        Assert.Equal(1, statistics.DocumentCount);
        InspectionResponse inspected = await client.Inspection.InspectAsync(new InspectionRequest { IndexName = "books", Resource = "Documents", Limit = 10 }, cancellationToken: Ct);
        using (JsonDocument data = JsonDocument.Parse(inspected.DataJson.Memory))
            Assert.NotEqual(JsonValueKind.Undefined, data.RootElement.ValueKind);

        RpcException unconfirmed = await Assert.ThrowsAsync<RpcException>(async () => await client.Indices.DeleteIndexAsync(new DeleteIndexRequest { IndexName = "books" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.FailedPrecondition, unconfirmed.StatusCode);
        Assert.Equal("confirmation_required", Failure(unconfirmed).Code);
        DeleteIndexResponse deleted = await client.Indices.DeleteIndexAsync(new DeleteIndexRequest
        {
            IndexName = "books",
            ConfirmationToken = ConfirmationTokens.Create("delete-index", "books"),
        }, cancellationToken: Ct);
        Assert.True(deleted.Deleted);
        RpcException gone = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.Indices.GetStatisticsAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct));
        Assert.Equal("index_not_found", Failure(gone).Code);
        Assert.Empty((await client.Indices.ListIndexesAsync(new Empty(), cancellationToken: Ct)).Indices);
    }

    [Fact]
    public async Task Int64ValuesAndCursorsStayExact()
    {
        const long beyondDouble = 9_007_199_254_740_993; // 2^53 + 1: not representable as a double.
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "books", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("big", $$"""{"title":"Large serial","isbn":"big","serial":{{beyondDouble}}}"""));
        bulk.Operations.Add(DocumentJson.Index("small", """{"title":"Small serial","isbn":"small","serial":1}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);

        SearchResponse first = await client.Search.SearchAsync(new SearchRequest
        {
            IndexName = "books",
            Query = Queries.QueryString("serial"),
            Size = 1,
            Sort = { new SortDefinition { Field = "serial", Direction = SortDirection.Descending } },
        }, cancellationToken: Ct);
        SearchHit hit = Assert.Single(first.Hits);
        Assert.Equal("big", hit.DocumentId);
        using (JsonDocument document = JsonDocument.Parse(hit.DocumentJson.Memory))
            Assert.Equal(beyondDouble, document.RootElement.GetProperty("serial").GetInt64());
        using (JsonDocument sortValues = JsonDocument.Parse(hit.SortValuesJson.Memory))
            Assert.Equal(beyondDouble, sortValues.RootElement[0].GetInt64());

        SearchResponse second = await client.Search.SearchAsync(new SearchRequest
        {
            IndexName = "books",
            Query = Queries.QueryString("serial"),
            Size = 1,
            Sort = { new SortDefinition { Field = "serial", Direction = SortDirection.Descending } },
            SearchAfterJson = first.NextSearchAfterJson,
        }, cancellationToken: Ct);
        Assert.Equal("small", Assert.Single(second.Hits).DocumentId);

        RpcException badCursor = await Assert.ThrowsAsync<RpcException>(async () => await client.Search.SearchAsync(new SearchRequest
        {
            IndexName = "books",
            Query = Queries.QueryString("serial"),
            SearchAfterJson = DocumentJson.FromJson("{not json"),
        }, cancellationToken: Ct));
        Assert.Equal("invalid_search_after", Failure(badCursor).Code);
    }

    [Fact]
    public async Task ScanStreamsEveryMatchFromOneSnapshotAndResumes()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        await IndexBooksAsync(client, 0, 250);

        ScanRequest request = new() { IndexName = "books", Query = Queries.QueryString("streaming"), BatchSize = 40 };
        List<string> seen = [];
        string? resumeCursor = null;
        using (AsyncServerStreamingCall<ScanBatch> call = client.Search.Scan(request, cancellationToken: Ct))
        {
            int batches = 0;
            await foreach (ScanBatch batch in call.ResponseStream.ReadAllAsync(cancellationToken: Ct))
            {
                Assert.Equal(250, batch.TotalHits);
                seen.AddRange(batch.Hits.Select(hit => hit.DocumentId));
                batches++;
                if (batches == 1)
                {
                    // Writes after the scan opened are invisible to it: the snapshot is fixed.
                    await IndexBooksAsync(client, 1000, 30);
                }
                if (batches == 3)
                    resumeCursor = DocumentJson.ToJson(batch.CursorJson);
            }
            Assert.Equal(7, batches);
        }
        Assert.Equal(250, seen.Count);
        Assert.Equal(250, seen.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(seen.Order(StringComparer.Ordinal), seen);

        // A resumed scan reads a fresh snapshot after the cursor, so it sees the later writes.
        List<string> resumed = [];
        await foreach (ScanBatch batch in client.ScanAsync(new ScanRequest { IndexName = "books", Query = Queries.QueryString("streaming"), BatchSize = 100, SearchAfterJson = DocumentJson.FromJson(resumeCursor!) }).WithCancellation(Ct))
            resumed.AddRange(batch.Hits.Select(hit => hit.DocumentId));
        Assert.Equal(280 - 120, resumed.Count);
        Assert.Equal("book-0120", resumed[0]);

        // Sorting by a stored field, descending, still visits every match once.
        List<string> bySerial = [];
        await foreach (ScanBatch batch in client.ScanAsync(new ScanRequest
        {
            IndexName = "books",
            Query = Queries.QueryString("streaming"),
            BatchSize = 64,
            IncludeDocuments = false,
            Sort = { new SortDefinition { Field = "serial", Direction = SortDirection.Descending } },
        }).WithCancellation(Ct))
        {
            Assert.All(batch.Hits, hit => Assert.True(hit.DocumentJson.IsEmpty));
            bySerial.AddRange(batch.Hits.Select(hit => hit.DocumentId));
        }
        Assert.Equal(280, bySerial.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("book-1029", bySerial[0]);

        RpcException tooLarge = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            await foreach (ScanBatch _ in client.ScanAsync(new ScanRequest { IndexName = "books", Query = Queries.QueryString("streaming"), BatchSize = 100_000 }).WithCancellation(Ct))
            {
            }
        });
        Assert.Equal("invalid_scan_request", Failure(tooLarge).Code);
    }

    [Fact]
    public async Task ScansAreBoundedInDurationAndConcurrency()
    {
        await using (ServerHostScope expiring = await ServerHostScope.StartAsync(HttpProtocols.Http2, configureCore: options => options.MaximumScanDuration = TimeSpan.FromTicks(1)))
        {
            using LeanCorpusClient client = expiring.CreateGrpcClient();
            await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
            await IndexBooksAsync(client, 0, 10);
            RpcException expired = await Assert.ThrowsAsync<RpcException>(async () =>
            {
                await foreach (ScanBatch _ in client.ScanAsync(new ScanRequest { IndexName = "books", Query = Queries.QueryString("streaming") }, maximumResumes: 2).WithCancellation(Ct))
                {
                }
            });
            Assert.Equal(StatusCode.Aborted, expired.StatusCode);
            LeanCorpusFailure failure = Failure(expired);
            Assert.Equal("scan_expired", failure.Code);
            Assert.True(failure.Retryable);
        }

        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2, configureCore: options => options.MaximumConcurrentScans = 1);
        using LeanCorpusClient scanner = host.CreateGrpcClient();
        await scanner.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        await IndexBooksAsync(scanner, 0, 50);
        ScanRequest small = new() { IndexName = "books", Query = Queries.QueryString("streaming"), BatchSize = 1 };

        // Hold the only slot with a server-side cursor. A half-read gRPC stream does not reliably hold it: the server
        // writes ahead into the HTTP/2 flow-control window and can finish a small scan before the client reads it.
        Rowles.LeanCorpus.Server.Abstractions.Services.IScanService scans = host.Services.GetRequiredService<Rowles.LeanCorpus.Server.Abstractions.Services.IScanService>();
        Rowles.LeanCorpus.Server.Abstractions.Services.IScanCursor holding = Assert.IsAssignableFrom<Rowles.LeanCorpus.Server.Abstractions.Services.IScanCursor>(
            (await scans.OpenScanAsync("books", new Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.ScanRequest(
                new Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.QueryStringDefinition("streaming"), BatchSize: 1), Ct)).Value);
        await using (holding)
        {
            RpcException limited = await Assert.ThrowsAsync<RpcException>(async () =>
            {
                using AsyncServerStreamingCall<ScanBatch> second = scanner.Search.Scan(small, cancellationToken: Ct);
                await second.ResponseStream.MoveNext(Ct);
            });
            Assert.Equal(StatusCode.ResourceExhausted, limited.StatusCode);
            Assert.Equal("scan_limit_reached", Failure(limited).Code);
        }

        // A gRPC scan abandoned part-way is cancelled when its call is disposed, which releases its snapshot and slot.
        using (AsyncServerStreamingCall<ScanBatch> abandoned = scanner.Search.Scan(small, cancellationToken: Ct))
            Assert.True(await abandoned.ResponseStream.MoveNext(Ct));
        int total = 0;
        for (int attempt = 0; attempt < 50 && total == 0; attempt++)
        {
            try
            {
                await foreach (ScanBatch batch in scanner.ScanAsync(new ScanRequest(small) { BatchSize = 50 }).WithCancellation(Ct))
                    total += batch.Hits.Count;
            }
            catch (RpcException exception) when (Failure(exception).Code == "scan_limit_reached")
            {
                await Task.Delay(20, Ct);
            }
        }
        Assert.Equal(50, total);
    }

    [Fact]
    public async Task IngestStreamsBatchesWithOrderedAcknowledgements()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);

        static async IAsyncEnumerable<IngestBatch> Batches()
        {
            for (int batch = 0; batch < 6; batch++)
            {
                IngestBatch message = new() { BatchId = $"batch-{batch}", IndexName = "books", IdempotencyKey = $"ingest-{batch}", Refresh = batch == 5 };
                for (int i = 0; i < 20; i++)
                    message.Operations.Add(Book(batch * 20 + i));
                if (batch == 2)
                    message.Operations[0].DocumentJson = DocumentJson.FromJson("{broken");
                yield return message;
                await Task.Yield();
            }
        }

        List<IngestAck> acks = [];
        await foreach (IngestAck ack in client.IngestAsync(Batches(), maximumInFlight: 2).WithCancellation(Ct))
            acks.Add(ack);

        Assert.Equal(["batch-0", "batch-1", "batch-2", "batch-3", "batch-4", "batch-5"], acks.Select(ack => ack.BatchId));
        Assert.Equal("invalid_document", acks[2].Failure.Code);
        Assert.All(acks.Where((_, index) => index != 2), ack =>
        {
            Assert.Null(ack.Failure);
            Assert.Equal(20, ack.Items.Count(item => item.Accepted));
            Assert.False(string.IsNullOrEmpty(ack.RequestId));
        });

        // Resending a batch with its idempotency key after a dropped stream does not apply it twice.
        static async IAsyncEnumerable<IngestBatch> Resend()
        {
            IngestBatch message = new() { BatchId = "again", IndexName = "books", IdempotencyKey = "ingest-0" };
            for (int i = 0; i < 20; i++)
                message.Operations.Add(Book(i));
            yield return message;
            await Task.CompletedTask;
        }
        IngestAck replay = Assert.Single(await client.IngestAsync(Resend(), cancellationToken: Ct).ToListAsync(cancellationToken: Ct));
        Assert.Null(replay.Failure);

        IndexStatisticsResponse statistics = await client.Indices.GetStatisticsAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct);
        Assert.Equal(100, statistics.DocumentCount);
    }

    [Fact]
    public async Task AStalledScanStreamDoesNotBlockSearchesOrWritesOnItsIndex()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2, configureCore: options => options.MaximumConcurrentScans = 1);
        using LeanCorpusClient client = host.CreateGrpcClient();
        CreateIndexRequest index = BooksIndex();
        index.Schema.Fields.Add(new FieldDefinition { Name = "padding", Type = FieldType.Text, Indexed = false, Stored = true });
        await client.Indices.CreateIndexAsync(index, cancellationToken: Ct);

        // About 8 MiB of stored documents, far more than the HTTP/2 flow-control windows: once the client stops
        // reading, the server's scan writer waits on back-pressure with its cursor open.
        const int documents = 2000;
        string padding = new('p', 4096);
        for (int offset = 0; offset < documents; offset += 100)
        {
            BulkDocumentsRequest bulk = new() { IndexName = "books", Refresh = offset + 100 >= documents };
            for (int i = offset; i < offset + 100; i++)
                bulk.Operations.Add(DocumentJson.Index($"book-{i:D4}", $$"""{"title":"Streaming book {{i}}","isbn":"isbn-{{i}}","serial":{{i}},"padding":"{{padding}}"}"""));
            BulkDocumentsResponse response = await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);
            Assert.All(response.Items, item => Assert.True(item.Accepted, item.Failure?.Message));
        }

        using AsyncServerStreamingCall<ScanBatch> stalled = client.Search.Scan(
            new ScanRequest { IndexName = "books", Query = Queries.QueryString("streaming"), BatchSize = 50 }, cancellationToken: Ct);
        Assert.True(await stalled.ResponseStream.MoveNext(Ct));
        int scanned = stalled.ResponseStream.Current.Hits.Count;

        // The stalled cursor still holds the only scan slot, so the stream really is stalled server-side.
        RpcException limited = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            using AsyncServerStreamingCall<ScanBatch> second = client.Search.Scan(new ScanRequest { IndexName = "books", Query = Queries.QueryString("streaming") }, cancellationToken: Ct);
            await second.ResponseStream.MoveNext(Ct);
        });
        Assert.Equal("scan_limit_reached", Failure(limited).Code);

        TimeSpan bound = TimeSpan.FromSeconds(30);
        SearchResponse found = await client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = Queries.Term("isbn", "isbn-7") }, cancellationToken: Ct).ResponseAsync.WaitAsync(bound, Ct);
        Assert.Equal(1, found.TotalHits);
        BulkDocumentsRequest late = new() { IndexName = "books", Refresh = true };
        late.Operations.Add(Book(5000));
        BulkDocumentsResponse written = await client.Documents.BulkDocumentsAsync(late, cancellationToken: Ct).ResponseAsync.WaitAsync(bound, Ct);
        Assert.True(written.Items[0].Accepted);

        // Reading again, the stream finishes its own snapshot, without the later write.
        while (await stalled.ResponseStream.MoveNext(Ct))
            scanned += stalled.ResponseStream.Current.Hits.Count;
        Assert.Equal(documents, scanned);
    }

    [Fact]
    public async Task IngestNamesTheRequestOfABatchItCannotRead()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);

        static async IAsyncEnumerable<IngestBatch> Batches()
        {
            foreach (string id in (string[])["unreadable", "good"])
            {
                IngestBatch message = new() { BatchId = id, IndexName = "books" };
                message.Operations.Add(Book(1));
                if (id == "unreadable")
                    message.Operations[0].DocumentJson = DocumentJson.FromJson("{broken");
                yield return message;
                await Task.Yield();
            }
        }

        List<IngestAck> acks = await client.IngestAsync(Batches(), cancellationToken: Ct).ToListAsync(cancellationToken: Ct);

        Assert.Equal(["unreadable", "good"], acks.Select(static ack => ack.BatchId));
        Assert.Equal("invalid_document", acks[0].Failure?.Code);
        Assert.True(acks[1].Acknowledged);
        Assert.All(acks, static ack => Assert.Matches("^[0-9a-f]{32}$", ack.RequestId));
        Assert.NotEqual(acks[0].RequestId, acks[1].RequestId);
    }

    [Fact]
    public async Task IngestSurfacesAProducerFailureInsteadOfWaitingForever()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);

        static async IAsyncEnumerable<IngestBatch> FailingProducer()
        {
            IngestBatch message = new() { BatchId = "batch-0", IndexName = "books", IdempotencyKey = "producer-0" };
            message.Operations.Add(Book(1));
            yield return message;
            await Task.Yield();
            throw new InvalidOperationException("controlled producer failure");
        }

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.IngestAsync(FailingProducer(), cancellationToken: Ct).ToListAsync(cancellationToken: Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal("controlled producer failure", failure.Message);
    }

    [Fact]
    public async Task IngestSurfacesAProducerThatFailsWhileItIsClosed()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        IngestBatch message = new() { BatchId = "batch-0", IndexName = "books", IdempotencyKey = "closing-0" };
        message.Operations.Add(Book(1));

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.IngestAsync(new FailsWhenClosed(message), cancellationToken: Ct).ToListAsync(cancellationToken: Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal("controlled close failure", failure.Message);
    }

    private sealed class FailsWhenClosed(IngestBatch only) : IAsyncEnumerable<IngestBatch>, IAsyncEnumerator<IngestBatch>
    {
        private int _moves;

        public IngestBatch Current => only;

        public IAsyncEnumerator<IngestBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(_moves++ == 0);

        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("controlled close failure"));
    }

    [Fact]
    public async Task GrpcCallsAuthenticateWithApiKeysAndReportFailuresInTrailers()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2, secured: true);
        using LeanCorpusClient anonymous = host.CreateGrpcClient();
        using LeanCorpusClient viewer = host.CreateGrpcClient(LeanCorpusRoles.Viewer);
        using LeanCorpusClient operatorClient = host.CreateGrpcClient(LeanCorpusRoles.Operator);
        using LeanCorpusClient administrator = host.CreateGrpcClient(LeanCorpusRoles.Administrator);

        RpcException unauthenticated = await Assert.ThrowsAsync<RpcException>(async () => await anonymous.Indices.ListIndexesAsync(new Empty(), cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, unauthenticated.StatusCode);
        Assert.Equal("unauthenticated", Failure(unauthenticated).Code);
        Assert.Equal("healthy", (await anonymous.Health.GetHealthAsync(new Empty(), cancellationToken: Ct)).Status);

        await administrator.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        RpcException forbidden = await Assert.ThrowsAsync<RpcException>(async () => await viewer.Indices.CreateIndexAsync(BooksIndex("other"), cancellationToken: Ct));
        Assert.Equal(StatusCode.PermissionDenied, forbidden.StatusCode);
        Assert.Equal("forbidden", Failure(forbidden).Code);
        Assert.False(string.IsNullOrEmpty(Failure(forbidden).RequestId));
        // Authorisation comes before validation, as over REST: a request without a schema is forbidden to an Operator and
        // invalid only for a caller who may create indexes.
        RpcException noSchemaForbidden = await Assert.ThrowsAsync<RpcException>(async () => await operatorClient.Indices.CreateIndexAsync(new CreateIndexRequest { IndexName = "schemaless" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.PermissionDenied, noSchemaForbidden.StatusCode);
        RpcException noSchemaInvalid = await Assert.ThrowsAsync<RpcException>(async () => await administrator.Indices.CreateIndexAsync(new CreateIndexRequest { IndexName = "schemaless" }, cancellationToken: Ct));
        Assert.Equal((StatusCode.InvalidArgument, "invalid_schema"), (noSchemaInvalid.StatusCode, Failure(noSchemaInvalid).Code));

        await IndexBooksAsync(operatorClient, 0, 5);
        Assert.Equal(5, (await viewer.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = Queries.QueryString("streaming") }, cancellationToken: Ct)).TotalHits);
        int scanned = 0;
        await foreach (ScanBatch batch in viewer.ScanAsync(new ScanRequest { IndexName = "books", Query = Queries.QueryString("streaming") }).WithCancellation(Ct))
            scanned += batch.Hits.Count;
        Assert.Equal(5, scanned);

        static async IAsyncEnumerable<IngestBatch> One()
        {
            IngestBatch message = new() { BatchId = "denied", IndexName = "books" };
            message.Operations.Add(Book(99));
            yield return message;
            await Task.CompletedTask;
        }
        RpcException ingestDenied = await Assert.ThrowsAsync<RpcException>(async () => await viewer.IngestAsync(One(), cancellationToken: Ct).ToListAsync(cancellationToken: Ct));
        Assert.Equal(StatusCode.PermissionDenied, ingestDenied.StatusCode);

        RpcException mergeDenied = await Assert.ThrowsAsync<RpcException>(async () => await viewer.Indices.ForceMergeAsync(new ForceMergeRequest { IndexName = "books" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.PermissionDenied, mergeDenied.StatusCode);
    }

    [Fact]
    public async Task StructuredQueriesRunOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        CreateIndexRequest create = BooksIndex();
        create.Schema.Fields[0].TermVectors = true;
        await client.Indices.CreateIndexAsync(create, cancellationToken: Ct);
        IndexSchemaResponse schema = await client.Indices.GetSchemaAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct);
        Assert.True(Assert.Single(schema.Schema.Fields, field => field.Name == "title").TermVectors);
        await IndexBooksAsync(client, 1, 20);

        async Task<string[]> Ids(Query query) =>
            (await client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = query, Size = 50 }, cancellationToken: Ct))
                .Hits.Select(hit => hit.DocumentId).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(20, (await Ids(Queries.Match("title", "STREAMING book"))).Length);
        Assert.Equal(["book-0003"], await Ids(Queries.Match("title", "book 3", MatchOperator.And)));
        Assert.Equal(["book-0005", "book-0006", "book-0007"], await Ids(Queries.Range("serial", 5L, 7L)));
        Assert.Equal(["book-0001", "book-0002"], await Ids(Queries.Range("serial", null, 3L, includeTo: false)));
        Assert.Equal(["book-0004", "book-0009"], await Ids(Queries.Terms("isbn", ["isbn-4", "isbn-9", "isbn-404"])));
        Assert.Equal(20, (await Ids(Queries.Exists("serial"))).Length);
        Assert.Equal(["book-0012"], await Ids(Queries.Intervals("title", IntervalRules.Match("book 12"))));
        Assert.Equal(["book-0012"], await Ids(Queries.ConstantScore(Queries.Fuzzy("isbn", "isbm-12", 1), 3f)));
        Assert.Contains("book-0012", await Ids(Queries.Fuzzy("isbn", "isbm-12")));
        Assert.Empty(await Ids(Queries.Fuzzy("isbn", "isbm-12", 0)));

        string[] hybrid = await Ids(Queries.Hybrid([Queries.Term("isbn", "isbn-2"), Queries.Range("serial", 2L, 2L)]));
        Assert.Equal(["book-0002"], hybrid);
        string[] similar = await Ids(Queries.MoreLikeThis("book-0001", ["title"], minWordLength: 1));
        Assert.NotEmpty(similar);
        Assert.DoesNotContain("book-0001", similar);

        RpcException missing = await Assert.ThrowsAsync<RpcException>(() =>
            client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = Queries.MoreLikeThis("absent", ["title"]) }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);
        Assert.Equal("document_not_found", Failure(missing).Code);

        RpcException nested = await Assert.ThrowsAsync<RpcException>(() =>
            client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = Queries.Boolean(must: [Queries.Hybrid([Queries.MatchAll(), Queries.MatchNone()])]) }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal("unsupported_query", Failure(nested).Code);
    }

    [Fact]
    public async Task FieldTypesCapabilitiesAndSchemaChangesWorkOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();

        ServerCapabilitiesResponse capabilities = await client.Indices.GetCapabilitiesAsync(new Empty(), cancellationToken: Ct);
        Assert.Contains(FieldType.GeoShape, capabilities.FieldTypes);
        Assert.Contains("Intervals", capabilities.QueryKinds);
        Assert.True(capabilities.Limits["MaximumSearchResults"] > 0);

        CreateIndexRequest create = new()
        {
            IndexName = "places",
            Schema = new IndexSchema
            {
                Fields =
                {
                    new FieldDefinition { Name = "area", Type = FieldType.GeoShape, Indexed = true, Stored = true },
                    new FieldDefinition { Name = "seen", Type = FieldType.DateTime, Indexed = true, Stored = true, DateFormat = "epoch_seconds", DateResolution = DateResolution.Days },
                },
            },
        };
        await client.Indices.CreateIndexAsync(create, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "places", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("square", """{"area":{"type":"Polygon","coordinates":[[[0,0],[2,0],[2,2],[0,2],[0,0]]]},"seen":1700000000}"""));
        bulk.Operations.Add(DocumentJson.Index("far", """{"area":{"type":"Point","coordinates":[40,40]},"seen":1700100000}"""));
        BulkDocumentsResponse written = await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);
        Assert.All(written.Items, item => Assert.True(item.Accepted, item.Failure?.Message));

        SearchResponse inside = await client.Search.SearchAsync(new SearchRequest
        {
            IndexName = "places",
            Query = Queries.GeoShape("area", """{"type":"Point","coordinates":[1,1]}"""),
        }, cancellationToken: Ct);
        Assert.Equal("square", Assert.Single(inside.Hits).DocumentId);
        SearchResponse sameDay = await client.Search.SearchAsync(new SearchRequest { IndexName = "places", Query = Queries.Terms("seen", ["1699999999"]) }, cancellationToken: Ct);
        Assert.Equal("square", Assert.Single(sameDay.Hits).DocumentId);

        IndexSchemaResponse schema = await client.Indices.GetSchemaAsync(new IndexRequest { IndexName = "places" }, cancellationToken: Ct);
        Assert.Equal("epoch_seconds", schema.Schema.Fields[1].DateFormat);
        Assert.True(schema.Capabilities["seen"].Sortable);

        UpdateSchemaRequest update = new() { IndexName = "places", Schema = schema.Schema.Clone() };
        update.Schema.Fields.Add(new FieldDefinition { Name = "label", Type = FieldType.Keyword, Indexed = true, Stored = true });
        SchemaCompatibilityResponse check = await client.Indices.CheckSchemaAsync(update, cancellationToken: Ct);
        Assert.True(check.Compatible);
        Assert.Equal(SchemaChangeKind.FieldAdded, Assert.Single(check.Changes).Kind);
        update.ConfirmationToken = ConfirmationTokens.Create("update-schema", "places");
        Assert.True((await client.Indices.UpdateSchemaAsync(update, cancellationToken: Ct)).Applied);

        UpdateSchemaRequest breaking = update.Clone();
        breaking.Schema.Fields[1].DateResolution = DateResolution.Milliseconds;
        RpcException refused = await Assert.ThrowsAsync<RpcException>(() => client.Indices.UpdateSchemaAsync(breaking, cancellationToken: Ct).ResponseAsync);
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Equal("schema_incompatible", Failure(refused).Code);
    }

    [Fact]
    public async Task AggregationsHighlightsSessionsAndCountWorkOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(new CreateIndexRequest
        {
            IndexName = "shop",
            Schema = new IndexSchema
            {
                Fields =
                {
                    new FieldDefinition { Name = "title", Type = FieldType.Text, Indexed = true, Stored = true },
                    new FieldDefinition { Name = "brand", Type = FieldType.Keyword, Indexed = true, Stored = true },
                    new FieldDefinition { Name = "price", Type = FieldType.Double, Indexed = true, Stored = true },
                    new FieldDefinition { Name = "listed", Type = FieldType.DateTime, Indexed = true, Stored = true },
                },
            },
        }, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "shop", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("a", """{"title":"Red running shoes","brand":"swift","price":60,"listed":"2024-05-01T00:00:00Z"}"""));
        bulk.Operations.Add(DocumentJson.Index("b", """{"title":"Blue running jacket","brand":"swift","price":90,"listed":"2024-05-20T00:00:00Z"}"""));
        bulk.Operations.Add(DocumentJson.Index("c", """{"title":"Trail running shoes","brand":"peak","price":120,"listed":"2024-06-02T00:00:00Z"}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);

        SearchRequest search = new()
        {
            IndexName = "shop",
            Query = Queries.Match("title", "shoes"),
            Highlight = new HighlightDefinition { PreTag = "<b>", PostTag = "</b>" },
            Collapse = new CollapseDefinition { Field = "brand" },
        };
        search.Facets.Add(new FacetDefinition { Name = "months", Field = "listed", Kind = FacetKind.DateHistogram, Interval = "month" });
        search.Aggregations.Add(new AggregationDefinition { Name = "price", Field = "price", Kind = AggregationKind.Stats });
        search.Aggregations.Add(new AggregationDefinition { Name = "median", Field = "price", Kind = AggregationKind.Percentiles, Percentiles = { 50 } });
        SearchResponse response = await client.Search.SearchAsync(search, cancellationToken: Ct);

        Assert.Equal(["a", "c"], response.Hits.Select(hit => hit.DocumentId).Order(StringComparer.Ordinal));
        Assert.All(response.Hits, hit => Assert.Contains("<b>shoes</b>", hit.Highlights["title"].Fragments[0], StringComparison.OrdinalIgnoreCase));
        Assert.Equal([1L, 1L], response.Facets[0].Buckets.Select(bucket => bucket.Count));
        AggregationResult price = response.Aggregations[0];
        Assert.Equal((AggregationKind.Stats, 2L, 60d, 120d, 90d), (price.Kind, price.Count, price.Min, price.Max, price.Average));
        Assert.Single(response.Aggregations[1].Percentiles);

        SearchSessionResponse session = await client.Search.OpenSessionAsync(new OpenSearchSessionRequest { IndexName = "shop", KeepAliveMilliseconds = 60_000 }, cancellationToken: Ct);
        BulkDocumentsRequest later = new() { IndexName = "shop", Refresh = true };
        later.Operations.Add(DocumentJson.Index("d", """{"title":"Spare laces","brand":"peak","price":5,"listed":"2024-07-01T00:00:00Z"}"""));
        await client.Documents.BulkDocumentsAsync(later, cancellationToken: Ct);
        CountResponse pinned = await client.Search.CountAsync(new CountRequest { IndexName = "shop", Query = Queries.MatchAll(), SessionId = session.SessionId }, cancellationToken: Ct);
        CountResponse latest = await client.Search.CountAsync(new CountRequest { IndexName = "shop", Query = Queries.MatchAll() }, cancellationToken: Ct);
        Assert.Equal((3L, 4L), (pinned.Count, latest.Count));
        Assert.Equal(session.CommitGeneration, pinned.CommitGeneration);
        await client.Search.CloseSessionAsync(new CloseSearchSessionRequest { IndexName = "shop", SessionId = session.SessionId }, cancellationToken: Ct);
        RpcException closed = await Assert.ThrowsAsync<RpcException>(() => client.Search.CountAsync(new CountRequest { IndexName = "shop", Query = Queries.MatchAll(), SessionId = session.SessionId }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.NotFound, "search_session_not_found"), (closed.StatusCode, Failure(closed).Code));

        ValidateQueryResponse valid = await client.Search.ValidateQueryAsync(new ValidateQueryRequest { IndexName = "shop", Query = Queries.Term("brand", "swift") }, cancellationToken: Ct);
        Assert.Equal((true, "brand:swift"), (valid.Valid, valid.Description));
        ValidateQueryResponse invalid = await client.Search.ValidateQueryAsync(new ValidateQueryRequest { IndexName = "shop", Query = Queries.Term("price", "x") }, cancellationToken: Ct);
        Assert.Equal((false, "invalid_query_field"), (invalid.Valid, invalid.Failure.Code));

        search.Aggregations.Add(new AggregationDefinition { Name = "bad", Field = "title", Kind = AggregationKind.Stats });
        RpcException refused = await Assert.ThrowsAsync<RpcException>(() => client.Search.SearchAsync(search, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.InvalidArgument, "invalid_aggregation"), (refused.StatusCode, Failure(refused).Code));
    }

    [Fact]
    public async Task SuggestRankEvaluationAndRescoreWorkOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(new CreateIndexRequest
        {
            IndexName = "shop",
            Schema = new IndexSchema { Fields = { new FieldDefinition { Name = "brand", Type = FieldType.Keyword, Indexed = true, Stored = true } } },
        }, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "shop", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("a", """{"brand":"swift"}"""));
        bulk.Operations.Add(DocumentJson.Index("b", """{"brand":"peak"}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);

        SuggestResponse corrected = await client.Search.SuggestAsync(new SuggestRequest { IndexName = "shop", Text = "swiff", Field = "brand" }, cancellationToken: Ct);
        Assert.Equal("swift", Assert.Single(Assert.Single(corrected.Entries).Options).Text);
        SuggestResponse completed = await client.Search.SuggestAsync(new SuggestRequest { IndexName = "shop", Text = "pe", Field = "brand", Mode = SuggestMode.Completion }, cancellationToken: Ct);
        Assert.Equal("peak", Assert.Single(Assert.Single(completed.Entries).Options).Text);

        RankEvaluationRequest evaluation = new() { IndexName = "shop", Metric = RankMetric.PrecisionAtK, K = 1 };
        evaluation.Requests.Add(new RatedQuery { Id = "q", Query = Queries.Term("brand", "peak"), Ratings = { new RatedDocument { DocumentId = "b", Rating = 1 } } });
        RankEvaluationResponse evaluated = await client.Search.EvaluateRankingAsync(evaluation, cancellationToken: Ct);
        Assert.Equal(1.0, evaluated.Score, 6);

        SearchResponse rescored = await client.Search.SearchAsync(new SearchRequest
        {
            IndexName = "shop",
            Query = Queries.MatchAll(),
            Size = 1,
            Rescore = new RescoreDefinition { Query = Queries.Term("brand", "swift"), WindowSize = 10, RescoreQueryWeight = 5 },
        }, cancellationToken: Ct);
        Assert.Equal("a", Assert.Single(rescored.Hits).DocumentId);
    }

    [Fact]
    public async Task BackupRestoreAndWatchWorkOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(new CreateIndexRequest
        {
            IndexName = "shop",
            Schema = new IndexSchema { Fields = { new FieldDefinition { Name = "brand", Type = FieldType.Keyword, Indexed = true, Stored = true } } },
        }, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "shop", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("a", """{"brand":"swift"}"""));
        bulk.Operations.Add(DocumentJson.Index("b", """{"brand":"peak"}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);

        OperationResponse started = await client.Operations.StartBackupAsync(new StartBackupRequest { IndexName = "shop", BackupName = "first" }, cancellationToken: Ct);
        List<OperationStatus> states = await WatchAsync(client, started.Operation.OperationId);
        Assert.Equal(OperationState.Succeeded, states[^1].State);
        Assert.Equal(OperationState.Queued, states[0].State);
        using (JsonDocument result = JsonDocument.Parse(states[^1].ResultJson.Memory))
            Assert.Equal("first", result.RootElement.GetProperty("backup").GetProperty("name").GetString());

        ListBackupsResponse backups = await client.Operations.ListBackupsAsync(new Google.Protobuf.WellKnownTypes.Empty(), cancellationToken: Ct);
        Assert.Equal("shop", Assert.Single(backups.Backups).IndexName);

        OperationResponse restore = await client.Operations.StartRestoreAsync(new StartRestoreRequest { BackupName = "first", IndexName = "shop-restored" }, cancellationToken: Ct);
        Assert.Equal(OperationState.Succeeded, (await WatchAsync(client, restore.Operation.OperationId))[^1].State);
        CountResponse restored = await client.Search.CountAsync(new CountRequest { IndexName = "shop-restored", Query = Queries.MatchAll() }, cancellationToken: Ct);
        Assert.Equal(2L, restored.Count);

        ListOperationsResponse listed = await client.Operations.ListOperationsAsync(new Google.Protobuf.WellKnownTypes.Empty(), cancellationToken: Ct);
        Assert.Equal(2, listed.Operations.Count);
        RpcException duplicate = await Assert.ThrowsAsync<RpcException>(() => client.Operations.StartBackupAsync(new StartBackupRequest { IndexName = "shop", BackupName = "first" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.AlreadyExists, "backup_exists"), (duplicate.StatusCode, Failure(duplicate).Code));
        RpcException unknown = await Assert.ThrowsAsync<RpcException>(() => client.Operations.GetOperationAsync(new OperationRequest { OperationId = "missing" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.NotFound, "operation_not_found"), (unknown.StatusCode, Failure(unknown).Code));
    }

    private static async Task<List<OperationStatus>> WatchAsync(LeanCorpusClient client, string operationId)
    {
        List<OperationStatus> states = [];
        using AsyncServerStreamingCall<OperationStatus> call = client.Operations.Watch(new OperationRequest { OperationId = operationId }, cancellationToken: Ct);
        await foreach (OperationStatus status in call.ResponseStream.ReadAllAsync(Ct))
            states.Add(status);
        return states;
    }

    [Fact]
    public async Task GetMultiGetAndDeleteByQueryWorkOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(new CreateIndexRequest
        {
            IndexName = "shop",
            Schema = new IndexSchema { Fields = { new FieldDefinition { Name = "brand", Type = FieldType.Keyword, Indexed = true, Stored = true } } },
        }, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "shop", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("a", """{"brand":"swift"}"""));
        bulk.Operations.Add(DocumentJson.Index("b", """{"brand":"peak"}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);

        GetDocumentResponse got = await client.Documents.GetDocumentAsync(new GetDocumentRequest { IndexName = "shop", DocumentId = "b" }, cancellationToken: Ct);
        using (JsonDocument body = JsonDocument.Parse(got.Document.DocumentJson.Memory))
            Assert.Equal("peak", body.RootElement.GetProperty("brand").GetString());
        RpcException missing = await Assert.ThrowsAsync<RpcException>(() => client.Documents.GetDocumentAsync(new GetDocumentRequest { IndexName = "shop", DocumentId = "zzz" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.NotFound, "document_not_found"), (missing.StatusCode, Failure(missing).Code));

        MultiGetRequest multi = new() { IndexName = "shop" };
        multi.DocumentIds.Add(["b", "zzz", "a"]);
        MultiGetResponse many = await client.Documents.MultiGetAsync(multi, cancellationToken: Ct);
        Assert.Equal([true, false, true], many.Documents.Select(document => document.Found));

        DeleteByQueryResponse deleted = await client.Documents.DeleteByQueryAsync(new DeleteByQueryRequest { IndexName = "shop", Query = Queries.Term("brand", "peak"), Refresh = true }, cancellationToken: Ct);
        Assert.Equal(1, deleted.Deleted);
        Assert.NotNull(deleted.WriteToken);
        CountResponse left = await client.Search.CountAsync(new CountRequest { IndexName = "shop", Query = Queries.MatchAll() }, cancellationToken: Ct);
        Assert.Equal(1L, left.Count);
    }

    [Fact]
    public async Task AnalyseAndTypedInspectionWorkOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        IndexSchema schema = new()
        {
            Fields =
            {
                new FieldDefinition { Name = "title", Type = FieldType.Text, Indexed = true, Stored = true, Analyser = "folded" },
                new FieldDefinition { Name = "brand", Type = FieldType.Keyword, Indexed = true, Stored = true },
            },
        };
        AnalysisDefinition folded = new() { Tokeniser = "standard" };
        folded.TokenFilters.Add(["lowercase", "accent_folding"]);
        schema.Analysis.Add("folded", folded);
        await client.Indices.CreateIndexAsync(new CreateIndexRequest { IndexName = "shop", Schema = schema }, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "shop", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("a", """{"title":"Café apple","brand":"swift"}"""));
        bulk.Operations.Add(DocumentJson.Index("b", """{"title":"Apple banana","brand":"peak"}"""));
        bulk.Operations.Add(DocumentJson.Index("c", """{"title":"Cherry apple","brand":"peak"}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);
        await client.Indices.CommitIndexAsync(new IndexRequest { IndexName = "shop" }, cancellationToken: Ct);

        AnalyseResponse analysed = await client.Indices.AnalyseAsync(new AnalyseRequest { IndexName = "shop", Text = "Café OLÉ", Field = "title", IncludeStages = true }, cancellationToken: Ct);
        Assert.Equal("folded", analysed.Analyser);
        Assert.Equal(["cafe", "ole"], analysed.Tokens.Select(token => token.Term));
        Assert.Equal((5, 8), (analysed.Tokens[1].StartOffset, analysed.Tokens[1].EndOffset));
        Assert.Equal(3, analysed.Stages.Count);
        AnalyseResponse builtIn = await client.Indices.AnalyseAsync(new AnalyseRequest { Text = "running", Analyser = "en" }, cancellationToken: Ct);
        Assert.Equal("run", Assert.Single(builtIn.Tokens).Term);
        RpcException badField = await Assert.ThrowsAsync<RpcException>(() => client.Indices.AnalyseAsync(new AnalyseRequest { IndexName = "shop", Text = "x", Field = "missing" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.InvalidArgument, "invalid_analyse_request"), (badField.StatusCode, Failure(badField).Code));

        List<string> streamed = [];
        int pages = 0;
        using (AsyncServerStreamingCall<TermsInspectionResponse> call = client.Inspection.StreamTerms(new TermsInspectionRequest { IndexName = "shop", Field = "title", Limit = 2 }, cancellationToken: Ct))
        {
            await foreach (TermsInspectionResponse page in call.ResponseStream.ReadAllAsync(Ct))
            {
                pages++;
                streamed.AddRange(page.Terms.Select(term => term.Term));
            }
        }
        Assert.Equal(["apple", "banana", "cafe", "cherry"], streamed);
        Assert.Equal(2, pages);

        PostingsInspectionResponse postings = await client.Inspection.InspectPostingsAsync(new PostingsInspectionRequest { IndexName = "shop", Field = "title", Term = "apple", Limit = 2 }, cancellationToken: Ct);
        Assert.Equal(["a", "b"], postings.Postings.Select(posting => posting.DocumentId));
        Assert.True(postings.HasNextAfterDocument);
        int streamedPostings = 0;
        using (AsyncServerStreamingCall<PostingsInspectionResponse> call = client.Inspection.StreamPostings(new PostingsInspectionRequest { IndexName = "shop", Field = "brand", Term = "peak", Limit = 1, ExcludePositions = true }, cancellationToken: Ct))
        {
            await foreach (PostingsInspectionResponse page in call.ResponseStream.ReadAllAsync(Ct))
                streamedPostings += page.Postings.Count;
        }
        Assert.Equal(2, streamedPostings);

        DocumentInspectionResponse document = await client.Inspection.InspectDocumentAsync(new DocumentInspectionRequest { IndexName = "shop", DocumentId = "b" }, cancellationToken: Ct);
        Assert.Equal(["b"], document.StoredFields["_id"].Values);
        RpcException absent = await Assert.ThrowsAsync<RpcException>(() => client.Inspection.InspectDocumentAsync(new DocumentInspectionRequest { IndexName = "shop", DocumentId = "zzz" }, cancellationToken: Ct).ResponseAsync);
        Assert.Equal((StatusCode.NotFound, "document_not_found"), (absent.StatusCode, Failure(absent).Code));

        CommitInspectionResponse commit = await client.Inspection.InspectCommitAsync(new IndexRequest { IndexName = "shop" }, cancellationToken: Ct);
        Assert.Equal(3, commit.LiveDocumentCount);
        Assert.NotEmpty(commit.Segments);
        FieldStatisticsResponse fields = await client.Inspection.InspectFieldStatisticsAsync(new IndexRequest { IndexName = "shop" }, cancellationToken: Ct);
        Assert.Equal("Text", fields.Fields.Single(field => field.Name == "title").SchemaType);
    }

    [Fact]
    public async Task CommitAndForceMergeRunOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        for (int batch = 0; batch < 6; batch++)
            await IndexBooksAsync(client, batch * 10, 10);

        MaintenanceResponse committed = await client.Indices.CommitIndexAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct);
        Assert.Equal("books", committed.IndexName);
        Assert.True(committed.CommitGeneration > 0);

        MaintenanceResponse merged = await client.Indices.ForceMergeAsync(new ForceMergeRequest { IndexName = "books", MaxSegments = 1 }, cancellationToken: Ct);
        Assert.True(merged.SegmentsBefore > 1);
        Assert.Equal(1, merged.SegmentsAfter);
        Assert.Equal(60, (await client.Indices.GetStatisticsAsync(new IndexRequest { IndexName = "books" }, cancellationToken: Ct)).DocumentCount);
    }

    [Fact]
    public async Task ValuesOutsideTheContractAreRefusedOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        await client.Indices.CreateIndexAsync(BooksIndex(), cancellationToken: Ct);
        await IndexBooksAsync(client, 0, 1);

        List<string> accepted = [];
        // A newer client's enum value must not turn into the nearest thing this server knows.
        await AssertInvalidAsync(client.Indices.UpdateAliasesAsync(new UpdateAliasesRequest { Actions = { new AliasAction { Kind = (AliasActionKind)99, Alias = "library", IndexName = "books" } } }, cancellationToken: Ct).ResponseAsync);
        await AssertInvalidAsync(client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = Queries.MatchAll(), Sort = { new SortDefinition { Field = "serial", Direction = (SortDirection)99 } } }, cancellationToken: Ct).ResponseAsync);
        await AssertInvalidAsync(client.Search.SuggestAsync(new SuggestRequest { IndexName = "books", Field = "title", Text = "bok", Mode = (SuggestMode)99 }, cancellationToken: Ct).ResponseAsync);
        await AssertInvalidAsync(client.Search.SearchAsync(new SearchRequest { IndexName = "books", Query = new Query { MultiMatch = new MultiMatchQuery { Fields = { "title" }, Text = "book", Type = (MultiMatchType)99 } } }, cancellationToken: Ct).ResponseAsync);
        RankEvaluationRequest ranking = new() { IndexName = "books", Metric = (RankMetric)99 };
        ranking.Requests.Add(new RatedQuery { Id = "one", Query = Queries.MatchAll(), Ratings = { new RatedDocument { DocumentId = "book-0000", Rating = 1 } } });
        await AssertInvalidAsync(client.Search.EvaluateRankingAsync(ranking, cancellationToken: Ct).ResponseAsync);

        // Durations that no TimeSpan holds, and a message left out.
        await AssertInvalidAsync(client.Search.OpenSessionAsync(new OpenSearchSessionRequest { IndexName = "books", KeepAliveMilliseconds = long.MaxValue }, cancellationToken: Ct).ResponseAsync);
        CreateIndexRequest endless = BooksIndex("endless");
        endless.Settings.CommitInterval = new Duration { Seconds = long.MaxValue };
        await AssertInvalidAsync(client.Indices.CreateIndexAsync(endless, cancellationToken: Ct).ResponseAsync);
        await AssertInvalidAsync(client.Indices.CreateIndexAsync(new CreateIndexRequest { IndexName = "shapeless" }, cancellationToken: Ct).ResponseAsync);
        await AssertInvalidAsync(client.Indices.CheckSchemaAsync(new UpdateSchemaRequest { IndexName = "books" }, cancellationToken: Ct).ResponseAsync);

        Assert.Empty(accepted);

        async Task AssertInvalidAsync(Task call, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            Exception? outcome = await Record.ExceptionAsync(() => call);
            if (outcome is not RpcException { StatusCode: StatusCode.InvalidArgument } refused || !Failure(refused).Code.StartsWith("invalid_", StringComparison.Ordinal))
                accepted.Add($"line {line}: {(outcome as RpcException)?.Status.ToString() ?? "accepted"}");
        }
    }

    [Fact]
    public async Task SortValuesOfDocumentsWithoutTheFieldPageOverGrpc()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        CreateIndexRequest create = BooksIndex();
        create.Schema.Fields.Add(new FieldDefinition { Name = "price", Type = FieldType.Double, Indexed = true, Stored = true });
        await client.Indices.CreateIndexAsync(create, cancellationToken: Ct);
        BulkDocumentsRequest bulk = new() { IndexName = "books", Refresh = true };
        bulk.Operations.Add(DocumentJson.Index("priced", """{"title":"Priced","price":5.5}"""));
        bulk.Operations.Add(DocumentJson.Index("free-1", """{"title":"Free"}"""));
        bulk.Operations.Add(DocumentJson.Index("free-2", """{"title":"Free"}"""));
        await client.Documents.BulkDocumentsAsync(bulk, cancellationToken: Ct);

        foreach (SortDirection direction in new[] { SortDirection.Ascending, SortDirection.Descending })
        {
            List<string> seen = [];
            SearchRequest search = new() { IndexName = "books", Query = Queries.MatchAll(), Size = 1, Sort = { new SortDefinition { Field = "price", Direction = direction } } };
            for (int page = 0; page < 4; page++)
            {
                SearchResponse response = await client.Search.SearchAsync(search, cancellationToken: Ct);
                seen.AddRange(response.Hits.Select(hit => hit.DocumentId));
                if (response.NextSearchAfterJson.IsEmpty)
                    break;
                search.SearchAfterJson = response.NextSearchAfterJson;
            }
            Assert.Equal(["free-1", "free-2", "priced"], seen.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task GrpcCallThatIsAlreadyCancelledFailsAsCancelled()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = host.CreateGrpcClient();
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        RpcException exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.Health.GetHealthAsync(new Empty(), cancellationToken: cancelled.Token));
        Assert.Equal(StatusCode.Cancelled, exception.StatusCode);
    }

    [Fact]
    public async Task GrpcServicesPassTheCallersCancellationOn()
    {
        using CancellationTokenSource source = new();
        FakeCallContext context = new(source.Token);
        LeanCorpusIndexGrpcService indices = new(Recorder<IIndexService>.Create(), Recorder<IIndexMaintenanceService>.Create());
        IndexRequest books = new() { IndexName = "books" };

        Func<Task>[] calls =
        [
            () => new LeanCorpusHealthGrpcService(Recorder<IHealthService>.Create()).GetHealth(new Empty(), context),
            () => indices.ListIndexes(new Empty(), context),
            () => indices.GetSchema(books, context),
            () => indices.GetStatistics(books, context),
            () => indices.DeleteIndex(new DeleteIndexRequest { IndexName = "books" }, context),
            () => new LeanCorpusDocumentGrpcService(Recorder<IDocumentService>.Create()).BulkDocuments(new BulkDocumentsRequest { IndexName = "books" }, context),
            () => new LeanCorpusSearchGrpcService(Recorder<ISearchService>.Create(), Recorder<IScanService>.Create()).Search(new SearchRequest
            {
                IndexName = "books",
                Query = Queries.Term("isbn", "grpc-1"),
            }, context),
            () => new LeanCorpusInspectionGrpcService(Recorder<IInspectionService>.Create()).Inspect(
                new InspectionRequest { IndexName = "books", Resource = "Documents", Limit = 1 }, context),
        ];
        foreach (Func<Task> call in calls)
            Assert.Equal(source.Token, (await Assert.ThrowsAsync<ReceivedTokenException>(call)).Token);
    }

    private sealed class ReceivedTokenException(CancellationToken token) : Exception
    {
        public CancellationToken Token { get; } = token;
    }

    /// <summary>Answers every call with the token it was given.</summary>
    public class Recorder<T> : System.Reflection.DispatchProxy where T : class
    {
        public static T Create() => Create<T, Recorder<T>>();

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
            => throw new ReceivedTokenException((CancellationToken)args!.Single(static argument => argument is CancellationToken)!);
    }

    private sealed class FakeCallContext(CancellationToken cancellationToken) : ServerCallContext
    {
        protected override string MethodCore => "method";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "peer";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore { get; } = cancellationToken;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore { get; } = new(null, []);
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}

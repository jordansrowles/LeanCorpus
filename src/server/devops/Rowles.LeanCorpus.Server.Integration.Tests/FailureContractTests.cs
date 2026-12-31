using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Client;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

/// <summary>
/// The same failure has the same code, request identifier and retry advice over REST and gRPC, with the status each
/// transport uses for its kind, and nothing internal in it.
/// </summary>
public sealed class FailureContractTests
{
    private const string Secret = "/srv/secret/indices/books";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Written out on purpose rather than read from the catalogue: a change to a published status has to be made here too.
    private static readonly (string Codes, int Http, StatusCode Grpc)[] s_statuses =
    [
        ("index_not_found document_not_found alias_not_found backup_not_found operation_not_found search_session_not_found endpoint_not_found", 404, StatusCode.NotFound),
        ("index_exists backup_exists", 409, StatusCode.AlreadyExists),
        ("schema_incompatible alias_conflict index_read_only index_unusable operation_target_changed reindex_incomplete", 409, StatusCode.FailedPrecondition),
        ("idempotency_conflict write_conflict scan_expired", 409, StatusCode.Aborted),
        ("unauthenticated session_expired", 401, StatusCode.Unauthenticated),
        ("forbidden inspection_denied feature_unavailable telemetry_not_allowed", 403, StatusCode.PermissionDenied),
        ("request_too_large document_too_large", 413, StatusCode.ResourceExhausted),
        ("scan_limit_reached search_session_limit_reached operation_queue_full", 429, StatusCode.ResourceExhausted),
        ("route_unavailable consistency_unavailable index_unavailable index_list_unavailable inspection_unavailable operation_store_unavailable server_stopping operation_interrupted write_not_acknowledged", 503, StatusCode.Unavailable),
        ("consistency_wait_timeout", 503, StatusCode.DeadlineExceeded),
        ("consistency_wait_cancelled request_cancelled", 503, StatusCode.Cancelled),
        ("unsupported_query unsupported_search unsupported_facet explain_not_supported inspection_not_supported durability_not_supported scan_not_supported method_not_allowed unsupported_media_type", 422, StatusCode.Unimplemented),
        ("confirmation_required confirmation_mismatch write_token_required", 400, StatusCode.FailedPrecondition),
        ("internal_error storage_error operation_failed codec_migration_failed empty_response upload_failed", 500, StatusCode.Internal),
        ("invalid_request invalid_json invalid_index_name invalid_schema invalid_topology invalid_settings invalid_document invalid_document_id invalid_bulk_request invalid_multi_get_request invalid_delete_request invalid_operation invalid_durability unknown_field multi_value_not_allowed schema_validation invalid_search_request invalid_scan_request invalid_suggest_request invalid_explain_request invalid_rank_evaluation_request invalid_query invalid_query_field invalid_range invalid_vector query_too_complex invalid_sort invalid_search_after invalid_collapse invalid_highlight invalid_facet invalid_facet_field invalid_aggregation aggregation_too_large invalid_write_token delete_by_query_too_large invalid_inspection_limit invalid_inspection_resource invalid_inspection_field invalid_inspection_request inspection_window_exceeded invalid_analyse_request invalid_alias invalid_alias_request invalid_reindex_request invalid_backup_name invalid_backup_parent invalid_backup_chain invalid_telemetry_request", 400, StatusCode.InvalidArgument),
    ];

    [Fact]
    public async Task EveryCode_IsTheSameFailureOverRestAndGrpc()
    {
        ApiFailure failure = new("index_not_found", "Test.");
        await using Hosts hosts = await Hosts.StartAsync(() => failure);

        HashSet<string> untested = [.. ApiFailureCatalog.All.Select(static definition => definition.Code)];
        foreach ((string codes, int http, StatusCode grpc) in s_statuses)
        {
            foreach (string code in codes.Split(' '))
            {
                Assert.True(untested.Remove(code), $"{code} is listed twice, or is not in the catalogue.");
                failure = new ApiFailure(code, $"The safe message of {code}.", Retryable: code.Length % 2 == 0);

                (JsonElement body, string restRequest) = await hosts.CountOverRestAsync((HttpStatusCode)http);
                Assert.Equal(code, body.GetProperty("code").GetString());
                Assert.Equal(failure.Message, body.GetProperty("detail").GetString());
                Assert.Equal(failure.Retryable, body.GetProperty("retryable").GetBoolean());
                Assert.Equal(ApiFailureCatalog.Find(code)!.Title, body.GetProperty("title").GetString());
                Assert.Equal($"https://leancorpus.com/server/11-errors.html#{code}", body.GetProperty("type").GetString());
                Assert.Equal(FailingServices.RequestId, restRequest);

                RpcException refused = await hosts.CountOverGrpcAsync();
                LeanCorpusFailure read = LeanCorpusFailure.FromException(refused);
                Assert.Equal(grpc, refused.StatusCode);
                Assert.Equal((code, failure.Message, failure.Retryable, FailingServices.RequestId, true), (read.Code, read.Message, read.Retryable, read.RequestId, read.IsServerFailure));
            }
        }
        Assert.Empty(untested);
    }

    [Fact]
    public void ErrorPage_ListsEveryCodeWithItsStatuses()
    {
        string page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Docs", "11-errors.md"));
        string[] documented = [.. page.Split('\n').Where(static line => line.StartsWith("| <a id=", StringComparison.Ordinal)).Select(static line => line.TrimEnd('\r'))];

        string[] expected = [.. ApiFailureCatalog.All.Select(static definition =>
        {
            (_, int http, StatusCode grpc) = s_statuses.Single(status => status.Codes.Split(' ').Contains(definition.Code));
            bool framework = definition.Audience == ApiFailureAudience.Framework;
            http = definition.Code switch { "method_not_allowed" => 405, "unsupported_media_type" => 415, _ => http };
            string scope = definition.Audience switch
            {
                ApiFailureAudience.Embedded => " Only in an operation status or the audit log.",
                ApiFailureAudience.Framework => " REST only.",
                ApiFailureAudience.Studio => " Studio only.",
                _ => string.Empty,
            };
            string again = definition.Retry switch { ApiFailureRetry.Never => "No", ApiFailureRetry.Later => "Yes, later", _ => "Check first" };
            return $"| <a id=\"{definition.Code}\"></a>`{definition.Code}` | {http} | {(framework ? "-" : grpc)} | {definition.Title}{scope} | {again} |";
        })];
        Assert.Equal(expected, documented);
    }

    [Fact]
    public async Task OpenApiProblem_DescribesTheBody()
    {
        await using Hosts hosts = await Hosts.StartAsync(static () => new ApiFailure("confirmation_required", "Test.", Details: new Dictionary<string, string> { ["confirmationToken"] = "abc" }));
        (JsonElement body, _) = await hosts.CountOverRestAsync(HttpStatusCode.BadRequest);
        Assert.Equal("abc", body.GetProperty("details").GetProperty("confirmationToken").GetString());

        using JsonDocument contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Docs", "lean-corpus-server.community.v1.openapi.json")));
        JsonElement schema = contract.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("Problem");
        Assert.Equal(schema.GetProperty("properties").EnumerateObject().Select(static property => property.Name), body.EnumerateObject().Select(static property => property.Name));
        Assert.Equal(
            schema.GetProperty("properties").EnumerateObject().Select(static property => property.Name).Where(static name => name != "details"),
            schema.GetProperty("required").EnumerateArray().Select(static name => name.GetString()));
    }

    [Fact]
    public async Task UnknownCode_IsPassedOnAsAServerFailure()
    {
        await using Hosts hosts = await Hosts.StartAsync(static () => new ApiFailure("invalid_phase_of_the_moon", "From the application's own policy."));

        (JsonElement body, _) = await hosts.CountOverRestAsync(HttpStatusCode.InternalServerError);
        Assert.Equal("invalid_phase_of_the_moon", body.GetProperty("code").GetString());
        Assert.Equal("about:blank", body.GetProperty("type").GetString());

        RpcException refused = await hosts.CountOverGrpcAsync();
        Assert.Equal(StatusCode.Internal, refused.StatusCode);
        Assert.Equal("invalid_phase_of_the_moon", LeanCorpusFailure.FromException(refused).Code);
    }

    [Fact]
    public async Task UnexpectedException_IsLoggedUnderTheRequestAndNotShown()
    {
        await using Hosts hosts = await Hosts.StartAsync(static () => throw new InvalidOperationException($"Could not read {Secret}."));

        (JsonElement body, string restRequest) = await hosts.CountOverRestAsync(HttpStatusCode.InternalServerError);
        Assert.Equal("internal_error", body.GetProperty("code").GetString());
        Assert.DoesNotContain("secret", body.GetRawText(), StringComparison.OrdinalIgnoreCase);

        RpcException refused = await hosts.CountOverGrpcAsync();
        LeanCorpusFailure read = LeanCorpusFailure.FromException(refused);
        Assert.Equal((StatusCode.Internal, "internal_error", true), (refused.StatusCode, read.Code, read.MayHaveBeenApplied));
        Assert.DoesNotContain("secret", refused.ToString() + string.Concat(refused.Trailers), StringComparison.OrdinalIgnoreCase);

        Assert.NotEqual(restRequest, read.RequestId);
        foreach (string request in new[] { restRequest, read.RequestId! })
        {
            (string Message, Exception? Exception) entry = Assert.Single(hosts.Errors, error => error.Message.Contains(request, StringComparison.Ordinal));
            Assert.Contains(Secret, entry.Exception!.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StreamThatFailsAfterItsFirstBatch_EndsWithAFailure()
    {
        await using Hosts hosts = await Hosts.StartAsync(static () => throw new IOException($"Could not read {Secret}."));
        using AsyncServerStreamingCall<V1.ScanBatch> call = hosts.Grpc.Search.Scan(new V1.ScanRequest { IndexName = "books", Query = new V1.Query { MatchAll = new V1.MatchAllQuery() } }, cancellationToken: Ct);

        Assert.True(await call.ResponseStream.MoveNext(Ct));
        RpcException broken = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(Ct));

        LeanCorpusFailure read = LeanCorpusFailure.FromException(broken);
        Assert.Equal((StatusCode.Internal, "internal_error"), (broken.StatusCode, read.Code));
        Assert.DoesNotContain("secret", broken.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Single(hosts.Errors, error => error.Message.Contains(read.RequestId!, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("GET", "/v1/no/such/endpoint", null, null, 404, "endpoint_not_found")]
    [InlineData("GET", "/V1/NO/SUCH/ENDPOINT", null, null, 404, "endpoint_not_found")]
    [InlineData("GET", "/v1/indices/books/count", null, null, 405, "method_not_allowed")]
    [InlineData("POST", "/v1/indices/books/count", "text/plain", "{}", 415, "unsupported_media_type")]
    [InlineData("POST", "/v1/indices/books/count", "application/json", "{", 400, "invalid_request")]
    [InlineData("POST", "/v1/indices/books/count", "application/json", "", 400, "invalid_request")]
    [InlineData("POST", "/v1/indices/books/count", "application/json", """{"query":{"kind":"Nonsense"}}""", 400, "invalid_request")]
    [InlineData("POST", "/v1/indices/books/forcemerge?maxSegments=many", null, null, 400, "invalid_request")]
    public async Task RequestsNoServiceSees_GetTheSameBody(string method, string path, string? contentType, string? content, int status, string code)
    {
        await using ServerHostScope server = await ServerHostScope.StartAsync(HttpProtocols.Http1);
        using HttpClient client = server.CreateHttpClient();
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        if (contentType is not null)
            request.Content = new StringContent(content!, Encoding.UTF8, contentType);

        using HttpResponseMessage response = await client.SendAsync(request, Ct);

        (JsonElement body, _) = await ReadProblemAsync(response, (HttpStatusCode)status);
        Assert.Equal(code, body.GetProperty("code").GetString());
        // Neither the framework's nor the server's type names belong in an answer.
        Assert.DoesNotContain("Rowles", body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("System.", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BodyOverTheHostsLimit_IsTooLarge()
    {
        await using ServerHostScope server = await ServerHostScope.StartAsync(HttpProtocols.Http1, configureServices: static services =>
            services.Configure<KestrelServerOptions>(static options => options.Limits.MaxRequestBodySize = 100));
        using HttpClient client = server.CreateHttpClient();
        using StringContent large = new($$"""{"query":null,"padding":"{{new string('a', 5_000)}}"}""", Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PostAsync("/v1/indices/books/count", large, Ct);

        (JsonElement body, _) = await ReadProblemAsync(response, HttpStatusCode.RequestEntityTooLarge);
        Assert.Equal("request_too_large", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PagesOutsideTheApi_KeepTheirOwnAnswers()
    {
        await using ServerHostScope server = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClientHandler handler = new() { AllowAutoRedirect = false };
        using HttpClient client = new(handler) { BaseAddress = server.Address };

        using HttpResponseMessage missing = await client.GetAsync("/no-such-page", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(await missing.Content.ReadAsByteArrayAsync(Ct));

        using HttpResponseMessage studio = await client.GetAsync("/studio/indices", Ct);
        Assert.InRange((int)studio.StatusCode, 300, 399);
    }

    [Fact]
    public async Task RefusedGrpcMessage_NamesItsRequest()
    {
        await using ServerHostScope server = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = server.CreateGrpcClient();

        // The suggest mode does not exist, which the mapper refuses before any service sees the request.
        RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await client.Search.SuggestAsync(new V1.SuggestRequest { IndexName = "books", Text = "a", Field = "title", Mode = (V1.SuggestMode)9 }, cancellationToken: Ct));

        LeanCorpusFailure read = LeanCorpusFailure.FromException(refused);
        Assert.Equal((StatusCode.InvalidArgument, "invalid_request"), (refused.StatusCode, read.Code));
        Assert.Equal(32, read.RequestId?.Length);
    }

    [Fact]
    public async Task ConfirmationToken_ReachesAGrpcCaller()
    {
        await using ServerHostScope server = await ServerHostScope.StartAsync(HttpProtocols.Http2);
        using LeanCorpusClient client = server.CreateGrpcClient();
        V1.CreateIndexRequest create = new() { IndexName = "books", Schema = new V1.IndexSchema() };
        create.Schema.Fields.Add(new V1.FieldDefinition { Name = "title", Type = V1.FieldType.Text, Indexed = true, Stored = true, Analyser = "standard" });
        await client.Indices.CreateIndexAsync(create, cancellationToken: Ct);

        RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await client.Indices.DeleteIndexAsync(new V1.DeleteIndexRequest { IndexName = "books" }, cancellationToken: Ct));
        LeanCorpusFailure read = LeanCorpusFailure.FromException(refused);
        Assert.Equal((StatusCode.FailedPrecondition, "confirmation_required"), (refused.StatusCode, read.Code));

        await client.Indices.DeleteIndexAsync(new V1.DeleteIndexRequest { IndexName = "books", ConfirmationToken = read.ConfirmationToken }, cancellationToken: Ct);
        Assert.Empty((await client.Indices.ListIndexesAsync(new Empty(), cancellationToken: Ct)).Indices);
    }

    #region Reading failures

    [Fact]
    public void CodesOfALaterServer_AreKept()
    {
        LeanCorpusFailure read = Read(StatusCode.Aborted, ("leancorpus-failure-code", "something_new_2"), ("leancorpus-retryable", "true"), ("leancorpus-request-id", "abc"));
        Assert.Equal(("something_new_2", true, "abc", true), (read.Code, read.Retryable, read.RequestId, read.IsServerFailure));
    }

    [Theory]
    [InlineData]
    [InlineData("")]
    [InlineData("Not A Code")]
    [InlineData("index_not_found", "forbidden")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void MissingOrMalformedCode_LeavesTheStatus(params string[] codes)
    {
        LeanCorpusFailure read = Read(StatusCode.Unavailable, [.. codes.Select(static code => ("leancorpus-failure-code", code))]);
        Assert.Equal(("Unavailable", false, null, false), (read.Code, read.Retryable, read.RequestId, read.IsServerFailure));
        Assert.True(read.MayHaveBeenApplied);
    }

    [Fact]
    public void MalformedDetails_DoNotHideTheCode()
    {
        LeanCorpusFailure read = Read(StatusCode.NotFound,
            ("leancorpus-failure-code", "index_not_found"), ("leancorpus-failure-code", "index_not_found"),
            ("leancorpus-retryable", "TRUE"), ("leancorpus-request-id", new string('a', 129)));
        Assert.Equal(("index_not_found", false, null), (read.Code, read.Retryable, read.RequestId));
    }

    [Theory]
    [InlineData(StatusCode.Cancelled, true, true)]
    [InlineData(StatusCode.DeadlineExceeded, true, true)]
    [InlineData(StatusCode.Internal, true, true)]
    [InlineData(StatusCode.Unknown, false, true)]
    [InlineData(StatusCode.Unavailable, false, true)]
    [InlineData(StatusCode.Unavailable, true, false)]
    [InlineData(StatusCode.Aborted, true, false)]
    [InlineData(StatusCode.InvalidArgument, true, false)]
    [InlineData(StatusCode.ResourceExhausted, true, false)]
    public void MayHaveBeenApplied_IsFalseOnlyWhenTheServerRefusedFirst(StatusCode status, bool fromServer, bool expected) =>
        Assert.Equal(expected, (fromServer ? Read(status, ("leancorpus-failure-code", "some_code")) : Read(status)).MayHaveBeenApplied);

    private static LeanCorpusFailure Read(StatusCode status, params (string Key, string Value)[] trailers)
    {
        Metadata metadata = [];
        foreach ((string key, string value) in trailers)
            metadata.Add(key, value);
        return LeanCorpusFailure.FromException(new RpcException(new Status(status, "Test."), metadata));
    }

    #endregion

    #region Hosts whose services fail

    private static async Task<(JsonElement Body, string RequestId)> ReadProblemAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        string text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(expected == response.StatusCode, $"Expected {expected}, got {response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        JsonElement body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal((int)expected, body.GetProperty("status").GetInt32());
        string requestId = Assert.Single(response.Headers.GetValues("X-Request-ID"));
        Assert.Equal(requestId, body.GetProperty("requestId").GetString());
        return (body, requestId);
    }

    /// <summary>One host per transport, since gRPC without TLS needs a listener of its own.</summary>
    private sealed class Hosts(ServerHostScope rest, ServerHostScope grpc, ConcurrentQueue<(string Message, Exception? Exception)> errors) : IAsyncDisposable
    {
        private readonly HttpClient _http = rest.CreateHttpClient();

        internal LeanCorpusClient Grpc { get; } = grpc.CreateGrpcClient();

        internal IEnumerable<(string Message, Exception? Exception)> Errors => errors;

        internal static async Task<Hosts> StartAsync(Func<ApiFailure> failure)
        {
            ConcurrentQueue<(string, Exception?)> errors = new();
            void Configure(IServiceCollection services)
            {
                services.AddSingleton(FailingServices.Create<ISearchService>(failure));
                services.AddSingleton<IScanService>(new FailingScans(failure));
                services.AddSingleton<ILoggerProvider>(new ErrorLog(errors));
            }
            ServerHostScope rest = await ServerHostScope.StartAsync(HttpProtocols.Http1, configureServices: Configure);
            return new Hosts(rest, await ServerHostScope.StartAsync(HttpProtocols.Http2, configureServices: Configure), errors);
        }

        internal async Task<(JsonElement Body, string RequestId)> CountOverRestAsync(HttpStatusCode expected)
        {
            using StringContent content = new("""{"query":{"kind":"matchAll"}}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await _http.PostAsync("/v1/indices/books/count", content, Ct);
            return await ReadProblemAsync(response, expected);
        }

        internal Task<RpcException> CountOverGrpcAsync() =>
            Assert.ThrowsAsync<RpcException>(async () => await Grpc.Search.CountAsync(new V1.CountRequest { IndexName = "books", Query = new V1.Query { MatchAll = new V1.MatchAllQuery() } }, cancellationToken: Ct));

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            Grpc.Dispose();
            await rest.DisposeAsync();
            await grpc.DisposeAsync();
        }
    }

    /// <summary>A service whose every method answers with the test's failure.</summary>
    public class FailingServices : DispatchProxy
    {
        internal const string RequestId = "0123456789abcdef0123456789abcdef";
        private Func<ApiFailure> _failure = null!;

        internal static T Create<T>(Func<ApiFailure> failure) where T : class
        {
            T service = Create<T, FailingServices>();
            ((FailingServices)(object)service)._failure = failure;
            return service;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            System.Type result = targetMethod!.ReturnType.GenericTypeArguments[0];
            ApiFailure failure = _failure();
            object failed = result.GetMethod("Failed")!.Invoke(null, [new ResponseMetadata(RequestId, "v1", DateTimeOffset.UnixEpoch), failure])!;
            return Activator.CreateInstance(targetMethod.ReturnType, failed);
        }
    }

    private sealed class FailingScans(Func<ApiFailure> failure) : IScanService
    {
        public ValueTask<ServiceResult<IScanCursor>> OpenScanAsync(string indexName, ScanRequest request, CancellationToken cancellationToken = default)
        {
            ServerRequestScope.Record(FailingServices.RequestId);
            return ValueTask.FromResult(ServiceResult<IScanCursor>.Success(new ResponseMetadata(FailingServices.RequestId, "v1", DateTimeOffset.UnixEpoch), new Cursor(failure)));
        }

        private sealed class Cursor(Func<ApiFailure> failure) : IScanCursor
        {
            private bool _read;

            public long TotalHits => 2;

            public long CommitGeneration => 1;

            public DateTimeOffset ExpiresUtc { get; } = DateTimeOffset.UtcNow.AddMinutes(5);

            public ValueTask<ScanBatch?> ReadNextAsync(CancellationToken cancellationToken = default)
            {
                if (_read)
                    throw new InvalidOperationException(failure().Message);
                _read = true;
                return ValueTask.FromResult<ScanBatch?>(new ScanBatch([], []));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ErrorLog(ConcurrentQueue<(string Message, Exception? Exception)> errors) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                errors.Enqueue((formatter(state, exception), exception));
        }

        public void Dispose()
        {
        }
    }

    #endregion
}

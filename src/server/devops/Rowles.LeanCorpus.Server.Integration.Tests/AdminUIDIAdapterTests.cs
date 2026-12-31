using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.Server.AdminUI;
using Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;
using Rowles.LeanCorpus.Server.AdminUI.Features.Documents;
using Rowles.LeanCorpus.Server.AdminUI.Features.Indices;
using Rowles.LeanCorpus.Server.AdminUI.Features.Maintenance;
using Rowles.LeanCorpus.Server.AdminUI.Features.Search;
using Rowles.LeanCorpus.Server.AdminUI.Features.Tools;
using Rowles.LeanCorpus.Server.AdminUI.Components.Shared;
using Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class AdminUIDIAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Admin UI over code-registered indexes

    [Fact]
    public async Task AdminViewsListInspectSearchAndMaintainCodeRegisteredIndexes()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root, adminUser: SignedIn());
            await using AsyncServiceScope scope = services.CreateAsyncScope();
            IndexCatalogue catalogue = scope.ServiceProvider.GetRequiredService<IndexCatalogue>();
            SearchActions search = scope.ServiceProvider.GetRequiredService<SearchActions>();
            MaintenanceActions maintenance = scope.ServiceProvider.GetRequiredService<MaintenanceActions>();
            DocumentActions documents = scope.ServiceProvider.GetRequiredService<DocumentActions>();

            var list = await catalogue.ListAsync(Ct);
            Assert.Null(list.Failure);
            Assert.Equal(["archive", "products"], list.Value!.Select(static row => row.Name));
            Assert.Equal(2, list.Value!.Single(static row => row.Name == "products").DocumentCount);

            var overview = await catalogue.OverviewAsync("products", Ct);
            Assert.Null(overview.Failure);
            Assert.NotEmpty(overview.Value!.Segments);
            Assert.All(overview.Value.Segments, static segment => Assert.False(string.IsNullOrEmpty(segment.Name)));
            Assert.Equal(2, overview.Value.Statistics!.DocumentCount);

            var sample = await search.SearchAsync("products", SearchActions.Parse(SearchActions.SampleRequest).Value!, Ct);
            Assert.Null(sample.Failure);
            Assert.Equal(2, sample.Value!.TotalHits);
            var term = SearchActions.Parse("""{ "query": { "kind": "term", "field": "body", "value": "kettle" }, "size": 10 }""").Value!;
            var hit = Assert.Single((await search.SearchAsync("products", term, Ct)).Value!.Hits);
            Assert.Equal("k1", hit.DocumentId);
            Assert.Equal("feature_unavailable", (await search.SearchAsync("products", term with { Consistency = RequestedConsistency.ReadYourWrites }, Ct)).Failure?.Code);
            Assert.Null((await search.SearchAsync("products", term with { Consistency = RequestedConsistency.Primary }, Ct)).Failure);
            Assert.True((await search.ExplainAsync("products", "k1", term.Query, Ct)).Value!.IsMatch);
            Assert.Equal(1, (await search.CountAsync("products", term.Query, Ct)).Value!.Count);

            // The workbench offers what the adapter serves, and nothing that needs a server.
            IndexTools tools = scope.ServiceProvider.GetRequiredService<IndexTools>();
            IReadOnlyList<WorkbenchAction> inspector = tools.Inspector("products");
            WorkbenchOutcome inspected = await inspector.Single(static action => action.Key == "inspect").Run("""{ "resource": 1, "limit": 1 }""", Ct);
            Assert.Null(inspected.Failure);
            Assert.Equal(System.Text.Json.JsonValueKind.Object, inspected.Result!.Value.ValueKind);
            Assert.Equal("feature_unavailable", (await inspector.Single(static action => action.Key == "field-statistics").Run(null, Ct)).Failure?.Code);
            WorkbenchAction multiGet = tools.Documents("products").Single(static action => action.Key == "multi-get");
            WorkbenchOutcome got = await multiGet.Run("""{ "documentIds": ["k1"] }""", Ct);
            Assert.Null(got.Failure);
            Assert.Contains("k1", got.Result!.Value.GetRawText(), StringComparison.Ordinal);
            Assert.Equal("invalid_json", (await multiGet.Run("not json", Ct)).Failure?.Code);
            ServerTools server = scope.ServiceProvider.GetRequiredService<ServerTools>();
            Assert.Null(server.Operations);
            Assert.Empty(server.StartOperations());
            Assert.Equal(["capabilities"], server.Diagnostics().Select(static action => action.Key));
            // What the adapter refuses is declared, so the components do not offer it.
            AdminAccess access = await scope.ServiceProvider.GetRequiredService<LeanCorpusAdminAccess>().GetAccessAsync(Ct);
            Assert.True(access.CanAdminister);
            Assert.False(access.Supports(OperationKind.CreateIndex));
            Assert.False(access.Supports(OperationKind.WriteDocuments));
            Assert.True(access.Supports(OperationKind.CommitIndex));
            Assert.All(tools.Documents("products").Where(static action => action.ChangesData), action => Assert.False(access.Supports(action.Operation!.Value)));
            Assert.Equal("invalid_request", SearchActions.Parse("""{ "query": { "kind": "matchAll" }, "size": 1000 }""").Failure?.Code);
            Assert.Equal("invalid_json", SearchActions.Parse("{").Failure?.Code);

            Assert.True((await maintenance.CommitAsync("products", Ct)).IsSuccess);
            Assert.True((await maintenance.ForceMergeAsync("products", 1, Ct)).IsSuccess);
            Assert.True((await maintenance.RefreshAsync("products", Ct)).IsSuccess);
            Assert.Equal("index_read_only", (await maintenance.CommitAsync("archive", Ct)).Failure?.Code);

            Assert.Equal("feature_unavailable", (await catalogue.CreateAsync("other", IndexCatalogue.SampleSchema, Ct)).Failure?.Code);
            Assert.Equal("feature_unavailable", (await catalogue.DeleteAsync("products", "products", Ct)).Failure?.Code);
            Assert.Equal("feature_unavailable", (await documents.IndexAsync("products", "k3", """{"body":"cup"}""", false, RequestedWriteDurability.Memory, "key-1", Ct)).Failure?.Code);
            Assert.Equal("teapot", (await documents.GetAsync("products", "k2", Ct)).Value!.Document!.Value.GetProperty("body").GetString());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AdminViewsRefuseAnonymousAndUnderPrivilegedCallers()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using (ServiceProvider anonymous = await BuildAsync(root, adminUser: new ClaimsPrincipal(new ClaimsIdentity())))
            {
                await using AsyncServiceScope scope = anonymous.CreateAsyncScope();
                Assert.Equal("unauthenticated", (await scope.ServiceProvider.GetRequiredService<IndexCatalogue>().ListAsync(Ct)).Failure?.Code);
            }

            await using ServiceProvider viewer = await BuildAsync(root, adminUser: SignedIn("Viewer"), operatorRole: "Operator");
            await using AsyncServiceScope viewerScope = viewer.CreateAsyncScope();
            Assert.Null((await viewerScope.ServiceProvider.GetRequiredService<IndexCatalogue>().ListAsync(Ct)).Failure);
            Assert.Equal("forbidden", (await viewerScope.ServiceProvider.GetRequiredService<MaintenanceActions>().CommitAsync("products", Ct)).Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ServicesReadDocumentsAndRefuseWhatNeedsASchema()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root);
            ISearchService search = services.GetRequiredService<ISearchService>();
            IDocumentService documents = services.GetRequiredService<IDocumentService>();

            var document = await documents.GetAsync("products", "k2", Ct);
            Assert.Equal("teapot", document.Value!.Document!.Value.GetProperty("body").GetString());
            Assert.Equal("document_not_found", (await documents.GetAsync("products", "missing", Ct)).Failure?.Code);
            var many = await documents.MultiGetAsync("products", new MultiGetRequest(["k1", "missing"]), Ct);
            Assert.Equal([true, false], many.Value!.Documents.Select(static item => item.Found));

            var boolean = new BooleanQueryDefinition(Should: [new TermQueryDefinition("body", "kettle"), new PrefixQueryDefinition("body", "tea")]);
            Assert.Equal(2, (await search.CountAsync("products", new CountRequest(boolean), Ct)).Value!.Count);
            Assert.Equal(1, (await search.CountAsync("products", new CountRequest(new TermsQueryDefinition("id", ["k1", "k9"])), Ct)).Value!.Count);

            Assert.Equal("feature_unavailable", (await search.SearchAsync("products", new SearchRequest(new MatchQueryDefinition("body", "kettle")), Ct)).Failure?.Code);
            Assert.Equal("feature_unavailable", (await search.SearchAsync("products", new SearchRequest(new MatchAllQueryDefinition(), Sort: [new SortDefinition("id", SortDirection.Ascending)]), Ct)).Failure?.Code);
            Assert.Equal("invalid_query", (await search.SearchAsync("products", new SearchRequest(new QueryStringDefinition("kettle AND (")), Ct)).Failure?.Code);
            Assert.Equal("index_not_found", (await search.SearchAsync("missing", new SearchRequest(new MatchAllQueryDefinition()), Ct)).Failure?.Code);

            var health = (await services.GetRequiredService<IHealthService>().GetHealthAsync(Ct)).Value!;
            Assert.True(health.IsHealthy);
            Assert.Equal(2, health.Indices!.Count);
            var reader = await services.GetRequiredService<IInspectionService>().InspectAsync("products", new InspectionRequest(InspectionResource.ReaderState, 1), Ct);
            Assert.Equal("Healthy", reader.Value!.Data.GetProperty("health").GetString());
            Assert.Equal("feature_unavailable", (await services.GetRequiredService<IIndexService>().GetSchemaAsync("products", Ct)).Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task QueryStringsShareTheRequestsClauseBudgetAndParserLimits()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root, static options => options.MaximumQueryClauses = 4);
            ISearchService search = services.GetRequiredService<ISearchService>();

            // One Boolean and two terms: three clauses, within the budget.
            Assert.Equal(2, (await search.CountAsync("products", new CountRequest(new QueryStringDefinition("kettle OR teapot")), Ct)).Value!.Count);
            Assert.Equal("query_too_complex", (await search.CountAsync("products", new CountRequest(new QueryStringDefinition("kettle OR teapot OR lid OR spout")), Ct)).Failure?.Code);

            // The same text nested in a Boolean query is charged to the enclosing budget.
            var nested = new BooleanQueryDefinition(Should: [new TermQueryDefinition("body", "lid"), new QueryStringDefinition("kettle OR teapot")]);
            Assert.Equal("query_too_complex", (await search.CountAsync("products", new CountRequest(nested), Ct)).Failure?.Code);

            string oversized = string.Join(' ', Enumerable.Repeat("kettle", 12_000));
            Assert.Equal("query_too_complex", (await search.CountAsync("products", new CountRequest(new QueryStringDefinition(oversized)), Ct)).Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task QueryStringsReadEachFieldWithItsAnalyser()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root, static options => options.FieldAnalysers["code"] = new KeywordAnalyser());
            ISearchService search = services.GetRequiredService<ISearchService>();

            foreach (string text in new[] { "Kett*", "[Kelso TO Kew]", "code:LS1", "code:L*", "code:\"LS1\"", "code:[LS1 TO LS2]", "KETTLE AND code:L?1" })
            {
                var found = await search.SearchAsync("products", new SearchRequest(new QueryStringDefinition(text), Size: 5), Ct);
                Assert.Equal((text, "k1"), (text, Assert.Single(found.Value!.Hits).DocumentId));
            }
            Assert.Equal(0, (await search.CountAsync("products", new CountRequest(new QueryStringDefinition("code:l*")), Ct)).Value!.Count);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AnAnalyserThatCannotBeSharedIsRefused()
    {
        var refused = Assert.Throws<ArgumentException>(static () => new ServiceCollection().AddLeanCorpusIndexAdmin(static options => options.FieldAnalysers["code"] = new SingleUseAnalyser()));
        Assert.Contains("'code'", refused.Message, StringComparison.Ordinal);
    }

    #endregion

    #region Settings

    [Theory]
    [InlineData("view", false, true)]
    [InlineData("administer", true, false)]
    public async Task EachPolicySetting_GuardsItsOwnActions(string guarded, bool canView, bool canAdminister)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            // The policy "operators" is the only one that this user does not meet.
            await using ServiceProvider services = await BuildAsync(root, adminUser: SignedIn("Viewer"), configureUI: options =>
            {
                if (guarded == "view")
                    options.ViewPolicy = "operators";
                else
                    options.AdministerPolicy = "operators";
            });
            await using AsyncServiceScope scope = services.CreateAsyncScope();
            LeanCorpusAdminAccess access = scope.ServiceProvider.GetRequiredService<LeanCorpusAdminAccess>();

            AdminAccess shown = await access.GetAccessAsync(Ct);
            Assert.Equal((canView, true, canAdminister), (shown.CanView, shown.CanOperate, shown.CanAdminister));
            foreach ((AdminPermission permission, bool expected) in new[] { (AdminPermission.View, canView), (AdminPermission.Operate, true), (AdminPermission.Administer, canAdminister) })
                Assert.Equal(expected, (await access.AuthoriseAsync(permission, Ct)).IsAllowed);
            Assert.Equal(canView ? null : "forbidden", (await scope.ServiceProvider.GetRequiredService<IndexCatalogue>().ListAsync(Ct)).Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, "admin-ui")]
    [InlineData("intranet", "intranet")]
    public async Task AuditTransport_NamesWhereAnActionCameFrom(string? setting, string expected)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root, adminUser: SignedIn(), configureUI: options => options.AuditTransport = setting ?? options.AuditTransport);
            await using AsyncServiceScope scope = services.CreateAsyncScope();
            string? transport = null;
            var result = await scope.ServiceProvider.GetRequiredService<LeanCorpusAdminAccess>().RunAsync(AdminPermission.View, _ =>
            {
                transport = InvocationCallerScope.Current?.Transport;
                return ValueTask.FromResult(ServiceResult<int>.Success(new ResponseMetadata("request", ServerApiVersions.V1, DateTimeOffset.UtcNow), 1));
            }, Ct);
            Assert.Null(result.Failure);
            Assert.Equal(expected, transport);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("search/admin")]
    [InlineData("/search/admin/")]
    public void PathPrefix_StartsEveryLink(string prefix)
    {
        LeanCorpusAdminUIOptions options = new() { PathPrefix = prefix };
        Assert.Equal("search/admin", AdminLinks.Root(options));
        Assert.StartsWith("search/admin/products", AdminLinks.Index(options, "products"), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(static () => new ServiceCollection().AddLeanCorpusAdminUI(static empty => empty.PathPrefix = "/"));
    }

    [Fact]
    public async Task IndexSettings_ChangeHowDocumentsAreFoundAndHowMuchAQueryMayAsk()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root, static options =>
            {
                options.DocumentIdField = "body";
                options.MaximumResults = 1;
                options.MaximumQueryDepth = 2;
            });
            ISearchService search = services.GetRequiredService<ISearchService>();
            IDocumentService documents = services.GetRequiredService<IDocumentService>();

            Assert.Null((await documents.GetAsync("products", "kettle", Ct)).Failure);
            Assert.Equal("document_not_found", (await documents.GetAsync("products", "k1", Ct)).Failure?.Code);
            var found = await search.SearchAsync("products", new SearchRequest(new TermQueryDefinition("id", "k2"), Size: 1), Ct);
            Assert.Equal("teapot", Assert.Single(found.Value!.Hits).DocumentId);

            Assert.Equal("invalid_search_request", (await search.SearchAsync("products", new SearchRequest(new MatchAllQueryDefinition(), Size: 2), Ct)).Failure?.Code);
            Assert.Null((await documents.MultiGetAsync("products", new MultiGetRequest(["kettle"]), Ct)).Failure);
            Assert.Equal("invalid_multi_get_request", (await documents.MultiGetAsync("products", new MultiGetRequest(["kettle", "teapot"]), Ct)).Failure?.Code);

            QueryDefinition query = new BooleanQueryDefinition(Must: [new TermQueryDefinition("body", "kettle")]);
            Assert.Equal(1, (await search.CountAsync("products", new CountRequest(query), Ct)).Value!.Count);
            Assert.Equal("query_too_complex", (await search.CountAsync("products", new CountRequest(new BooleanQueryDefinition(Must: [query])), Ct)).Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    #endregion

    private static ClaimsPrincipal SignedIn(string role = "Administrator") =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user:tester"), new Claim(ClaimTypes.Name, "tester"), new Claim(ClaimTypes.Role, role)], "test"));

    private static async Task<ServiceProvider> BuildAsync(
        string root,
        Action<LeanCorpusIndexAdminOptions>? configure = null,
        ClaimsPrincipal? adminUser = null,
        string? operatorRole = null,
        Action<LeanCorpusAdminUIOptions>? configureUI = null)
    {
        // A read-only open needs an existing committed index, so create the archive first.
        await using (ServiceProvider seed = new ServiceCollection()
            .AddLeanCorpus(indexes => indexes.Add("archive", definition =>
            {
                definition.Path = Path.Combine(root, "archive");
                definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
            }))
            .BuildServiceProvider())
        {
            LeanCorpusIndexReference archive = await seed.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("archive", Ct);
            using LeanCorpusIndexOperation seeding = archive.EnterOperation();
            seeding.Commit();
        }

        ServiceCollection collection = new();
        if (adminUser is not null)
        {
            collection.AddLogging();
            collection.AddLeanCorpusAdminUI(options =>
            {
                if (operatorRole is not null)
                    options.OperatePolicy = "operators";
                configureUI?.Invoke(options);
            });
            collection.AddAuthorizationCore(options => options.AddPolicy("operators", policy => policy.RequireRole(operatorRole ?? "Operator")));
            collection.AddScoped<AuthenticationStateProvider>(_ => new FixedAuthenticationState(adminUser));
        }
        ServiceProvider services = collection
            .AddLeanCorpus(indexes => indexes
                .Add("products", definition =>
                {
                    definition.Path = Path.Combine(root, "products");
                    definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
                })
                .Add("archive", definition =>
                {
                    definition.Path = Path.Combine(root, "archive");
                    definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
                    definition.Mode = LeanCorpusIndexOpenMode.ReadOnly;
                }))
            .AddLeanCorpusIndexAdmin(options =>
            {
                options.DefaultSearchField = "body";
                configure?.Invoke(options);
            })
            // Fluent UI registers browser services that need a circuit, so only the plain host validates every registration.
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = adminUser is null });

        LeanCorpusIndexReference products = await services.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("products", Ct);
        using LeanCorpusIndexOperation operation = products.EnterOperation();
        foreach ((string id, string body, string code) in new[] { ("k1", "kettle", "LS1"), ("k2", "teapot", "YO1") })
        {
            LeanDocument document = new();
            document.Add(new StringField("id", id, stored: true));
            document.Add(new TextField("body", body, stored: true));
            document.Add(new StringField("code", code));
            await operation.Writer.AddDocumentAsync(document, Ct);
        }
        operation.Commit(refresh: true);
        return services;
    }

    private sealed class SingleUseAnalyser : IAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink) => sink.Add(input, 0, input.Length);
    }

    private sealed class FixedAuthenticationState(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }
}

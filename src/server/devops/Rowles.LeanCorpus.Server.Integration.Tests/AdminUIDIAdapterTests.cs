using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.AdminUI.DependencyInjection;
using Rowles.LeanCorpus.AdminUI.Models;
using Rowles.LeanCorpus.AdminUI.Services;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class AdminUIDIAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Admin UI over code-registered indexes

    [Fact]
    public async Task AdminPagesListInspectQueryAndMaintainCodeRegisteredIndexes()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "admin-ui-di-");
        try
        {
            await using ServiceProvider services = await BuildAsync(root);
            LeanCorpusAdminQueries queries = services.GetRequiredService<LeanCorpusAdminQueries>();

            IndexListModel list = await queries.ListAsync(static name => name, Ct);
            Assert.Null(list.Error);
            Assert.Equal(["archive", "products"], list.Rows.Select(static row => row.Name));
            Assert.Equal(2, list.Rows.Single(static row => row.Name == "products").DocumentCount);

            IndexDetailsModel details = await queries.DetailsAsync("products", new AdminCapabilities(true, true), static name => name, Ct);
            Assert.Null(details.Error);
            Assert.NotEmpty(details.Segments);
            Assert.Equal(2, details.Statistics!.DocumentCount);

            QueryRunModel sample = await queries.QueryAsync("products", LeanCorpusAdminQueries.SampleQuery, 10, null, Ct);
            Assert.Null(sample.Error);
            Assert.Equal(2, sample.Response!.TotalHits);
            QueryRunModel explained = await queries.QueryAsync("products", """{ "kind": "term", "field": "body", "value": "kettle" }""", 10, "k1", Ct);
            Assert.Null(explained.Error);
            Assert.Equal("k1", Assert.Single(explained.Response!.Hits).DocumentId);
            Assert.True(explained.Explanation!.IsMatch);

            Assert.True((await queries.RunAsync("products", "commit", cancellationToken: Ct)).Succeeded);
            Assert.True((await queries.RunAsync("products", "forcemerge", 1, Ct)).Succeeded);
            Assert.True((await queries.RunAsync("products", "refresh", cancellationToken: Ct)).Succeeded);
            Assert.Contains("index_read_only", (await queries.RunAsync("archive", "commit", cancellationToken: Ct)).Message, StringComparison.Ordinal);

            Assert.Contains("feature_unavailable", (await queries.CreateAsync("other", LeanCorpusAdminQueries.SampleSchema, Ct)).Message, StringComparison.Ordinal);
            Assert.Contains("feature_unavailable", (await queries.DeleteAsync("products", "products", Ct)).Message, StringComparison.Ordinal);
            Assert.Contains("feature_unavailable", (await queries.IndexDocumentAsync("products", "k3", """{"body":"cup"}""", Ct)).Message, StringComparison.Ordinal);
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

    #endregion

    private static async Task<ServiceProvider> BuildAsync(string root, Action<LeanCorpusIndexAdminOptions>? configure = null)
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

        ServiceProvider services = new ServiceCollection()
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
            .AddSingleton<LeanCorpusAdminQueries>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        LeanCorpusIndexReference products = await services.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("products", Ct);
        using LeanCorpusIndexOperation operation = products.EnterOperation();
        foreach ((string id, string body) in new[] { ("k1", "kettle"), ("k2", "teapot") })
        {
            LeanDocument document = new();
            document.Add(new StringField("id", id, stored: true));
            document.Add(new TextField("body", body, stored: true));
            await operation.Writer.AddDocumentAsync(document, Ct);
        }
        operation.Commit(refresh: true);
        return services;
    }
}

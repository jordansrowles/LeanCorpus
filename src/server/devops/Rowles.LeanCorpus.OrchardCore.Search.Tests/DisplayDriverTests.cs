using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using OrchardCore.Abstractions.Indexing;
using OrchardCore.DisplayManagement.Handlers;
using OrchardCore.DisplayManagement.ModelBinding;
using OrchardCore.Indexing;
using OrchardCore.Indexing.Models;
using OrchardCore.Infrastructure.Entities;
using Query = OrchardCore.Queries.Query;
using Rowles.LeanCorpus.OrchardCore.Search.Drivers;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.OrchardCore.Search.Queries;

namespace Rowles.LeanCorpus.OrchardCore.Search.Tests;

[Trait("Area", "Orchard")]
public sealed class DisplayDriverTests
{
    [Fact]
    public async Task ProfileSavesDistinctAnalysedFieldsAndRejectsInvalidEdits()
    {
        await using var fixture = new ProviderFixture();
        using var services = await CreateServicesAsync(fixture);
        var driver = new LeanCorpusIndexProfileDisplayDriver(services);
        var profile = fixture.Profile;
        var valid = ProfileEdit("keyword", "Title", "Title");
        Assert.NotNull(await driver.UpdateAsync(profile, valid));
        Assert.True(valid.Updater.ModelState.IsValid);
        var saved = profile.GetLeanCorpusMetadata();
        Assert.Equal("keyword", saved.DefaultAnalyser);
        Assert.Equal(["Title"], saved.SearchFields);

        foreach (var edit in new[] { ProfileEdit("unknown", "Title"), ProfileEdit("standard", "Tag"), ProfileEdit("standard", "Missing") })
        {
            Assert.NotNull(await driver.UpdateAsync(profile, edit));
            Assert.False(edit.Updater.ModelState.IsValid);
            Assert.True(LeanCorpusIndexProfileMetadataExtensions.MetadataEquals(saved, profile.GetLeanCorpusMetadata()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfileRejectsUnavailableSchemaWithoutLosingSettings(bool corrupt)
    {
        await using var fixture = new ProviderFixture();
        using var services = await CreateServicesAsync(fixture);
        var driver = new LeanCorpusIndexProfileDisplayDriver(services);
        var profile = fixture.Profile;
        var initial = ProfileEdit("standard", "Title");
        await driver.UpdateAsync(profile, initial);
        Assert.True(initial.Updater.ModelState.IsValid);
        var path = fixture.Paths.Resolve(profile.IndexFullName).SchemaPath;
        if (corrupt)
            await File.WriteAllTextAsync(path, "{", TestContext.Current.CancellationToken);
        else
            File.Delete(path);
        var edit = ProfileEdit("keyword", "Title");
        Assert.NotNull(await driver.UpdateAsync(profile, edit));
        Assert.True(edit.Updater.ModelState.ContainsKey(nameof(LeanCorpusIndexProfileViewModel.SearchFields)));
        var error = Assert.Single(edit.Updater.ModelState[nameof(LeanCorpusIndexProfileViewModel.SearchFields)]!.Errors);
        Assert.Contains("Rebuild", error.ErrorMessage, StringComparison.Ordinal);
        var saved = profile.GetLeanCorpusMetadata();
        Assert.Equal("standard", saved.DefaultAnalyser);
        Assert.Equal(["Title"], saved.SearchFields);
    }

    [Fact]
    public async Task StoredQueryUsesSelectedProfileAndPreservesLastValidQuery()
    {
        await using var fixture = new ProviderFixture();
        using var services = await CreateServicesAsync(fixture);
        var driver = new LeanCorpusQueryDisplayDriver(services);
        var query = new Query { Source = "LeanCorpus", Schema = "{" };
        const string json = """{"index":"Other","query":{"type":"match","field":"Title","value":"garden"}}""";
        var valid = QueryEdit("Search", json);
        Assert.NotNull(await driver.EditAsync(query, valid));
        Assert.NotNull(await driver.UpdateAsync(query, valid));
        Assert.True(valid.Updater.ModelState.IsValid);
        string saved = query.Schema;
        using var parsed = JsonDocument.Parse(saved);
        Assert.Equal("Search", parsed.RootElement.GetProperty("index").GetString());
        Assert.Equal("garden", parsed.RootElement.GetProperty("query").GetProperty("value").GetString());

        foreach (var edit in new[] { QueryEdit("Unknown", json), QueryEdit("Search", "{"), QueryEdit("Search", "[]"),
            QueryEdit("Search", """{"query":{"type":"exists","field":"Missing"}}""") })
        {
            Assert.NotNull(await driver.UpdateAsync(query, edit));
            Assert.False(edit.Updater.ModelState.IsValid);
            Assert.Equal(saved, query.Schema);
        }
    }

    private static async Task<ServiceProvider> CreateServicesAsync(ProviderFixture fixture)
    {
        fixture.Profile.Name = "Site search";
        fixture.Profile.IndexName = "Search";
        fixture.Profile.ProviderName = "LeanCorpus";
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var document = new DocumentIndex("one");
        document.Set("Title", "garden", DocumentIndexOptions.None);
        document.Set("Tag", "guide", DocumentIndexOptions.Keyword);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [document]));
        return new ServiceCollection()
            .AddSingleton(fixture.Paths)
            .AddSingleton(fixture.Schemas)
            .AddSingleton(new LeanCorpusQueryCompiler())
            .AddSingleton<IIndexProfileManager>(new Profiles(fixture.Profile))
            .BuildServiceProvider();
    }

    private static UpdateEditorContext ProfileEdit(string analyser, params string[] fields)
        => Editor<LeanCorpusIndexProfileViewModel>(model =>
        {
            model.DefaultAnalyser = analyser;
            model.SearchFields = fields;
        });

    private static UpdateEditorContext QueryEdit(string index, string json)
        => Editor<LeanCorpusQueryViewModel>(model =>
        {
            model.IndexName = index;
            model.Json = json;
        });

    // The drivers bind a form and return a shape descriptor. Rendering belongs to the host.
    private static UpdateEditorContext Editor<T>(Action<T> bind) where T : class
        => new(null!, "", false, "", null!, null!, new Form(model => bind(Assert.IsType<T>(model))));

    private sealed class Form(Action<object> bind) : IUpdateModel
    {
        public ModelStateDictionary ModelState { get; } = new();
        public Task<bool> TryUpdateModelAsync<T>(T model, string prefix) where T : class
        {
            bind(model);
            return Task.FromResult(true);
        }
        public Task<bool> TryUpdateModelAsync<T>(T model) where T : class => throw new NotSupportedException();
        public Task<bool> TryUpdateModelAsync<T>(T model, string prefix, params Expression<Func<T, object>>[] includeExpressions) where T : class => throw new NotSupportedException();
        public bool TryValidateModel(object model) => throw new NotSupportedException();
        public bool TryValidateModel(object model, string prefix) => throw new NotSupportedException();
    }

    private sealed class Profiles(IndexProfile profile) : IIndexProfileManager
    {
        public ValueTask<IEnumerable<IndexProfile>> GetByProviderAsync(string provider)
        {
            Assert.Equal(profile.ProviderName, provider);
            return ValueTask.FromResult<IEnumerable<IndexProfile>>([profile]);
        }

        public ValueTask<IndexProfile> FindByIdAsync(string id) => throw new NotSupportedException();
        public ValueTask<IndexProfile> FindByNameAndProviderAsync(string name, string provider) => throw new NotSupportedException();
        public ValueTask<IEnumerable<IndexProfile>> GetAllAsync() => throw new NotSupportedException();
        public ValueTask<PageResult<IndexProfile>> PageAsync<T>(int page, int size, T query) where T : QueryContext => throw new NotSupportedException();
        public ValueTask<bool> DeleteAsync(IndexProfile index) => throw new NotSupportedException();
        public ValueTask<IndexProfile> NewAsync(string provider, string type, JsonNode data) => throw new NotSupportedException();
        public ValueTask CreateAsync(IndexProfile index) => throw new NotSupportedException();
        public ValueTask UpdateAsync(IndexProfile index, JsonNode data) => throw new NotSupportedException();
        public ValueTask<ValidationResultDetails> ValidateAsync(IndexProfile index) => throw new NotSupportedException();
        public ValueTask<IEnumerable<IndexProfile>> GetAsync(string provider, string type) => throw new NotSupportedException();
        public ValueTask SynchronizeAsync(IndexProfile index) => throw new NotSupportedException();
        public ValueTask ResetAsync(IndexProfile index) => throw new NotSupportedException();
        public ValueTask<IndexProfile> FindByNameAsync(string name) => throw new NotSupportedException();
    }
}

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Unit tests for the <see cref="AnalysingSuggester"/> and <see cref="FreeTextSuggester"/>
/// facades: their null guards and their argument-forwarding contracts to the underlying searcher.
/// Delegation is exercised against an empty searcher, so no index needs to be built.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class SuggesterFacadeTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public SuggesterFacadeTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private IndexSearcher CreateEmptySearcher()
    {
        var path = Path.Combine(_fixture.Path, $"empty_{Guid.NewGuid():N}");
        return new IndexSearcher(new MMapDirectory(path));
    }

    [Fact]
    public void AnalysingSuggester_Suggest_NullSearcher_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => AnalysingSuggester.Suggest(null!, "ap", "body", new StandardAnalyser()));
    }

    [Fact]
    public void FreeTextSuggester_Suggest_NullSearcher_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => FreeTextSuggester.Suggest(null!, "new ", "body", new StandardAnalyser()));
    }

    [Fact]
    public void AnalysingSuggester_Suggest_NullAnalyser_ThrowsArgumentNullException()
    {
        using var searcher = CreateEmptySearcher();

        Assert.Throws<ArgumentNullException>(
            () => AnalysingSuggester.Suggest(searcher, "ap", "body", null!));
    }

    [Fact]
    public void FreeTextSuggester_Suggest_NullAnalyser_ThrowsArgumentNullException()
    {
        using var searcher = CreateEmptySearcher();

        Assert.Throws<ArgumentNullException>(
            () => FreeTextSuggester.Suggest(searcher, "new ", "body", null!));
    }

    [Fact]
    public void AnalysingSuggester_Suggest_EmptyIndex_ReturnsEmpty()
    {
        using var searcher = CreateEmptySearcher();

        var suggestions = AnalysingSuggester.Suggest(searcher, "ap", "body", new StandardAnalyser());

        Assert.Empty(suggestions);
    }

    [Fact]
    public void AnalysingSuggester_Suggest_ContextFilter_KeepsOnlyTheTermsOfMatchingDocuments()
    {
        using var searcher = CreateSearcher(("apple", "fruit"), ("apron", "clothing"));

        IEnumerable<string> Suggest(Query? filter) => AnalysingSuggester
            .Suggest(searcher, "ap", "body", new StandardAnalyser(), contextFilter: filter)
            .Select(static suggestion => suggestion.Term).Order(StringComparer.Ordinal);

        Assert.Equal(["apple", "apron"], Suggest(null));
        Assert.Equal(["apple"], Suggest(new TermQuery("category", "fruit")));
        Assert.Empty(Suggest(new TermQuery("category", "furniture")));
    }

    [Fact]
    public void FreeTextSuggester_Suggest_EmptyIndex_ReturnsEmpty()
    {
        using var searcher = CreateEmptySearcher();

        var suggestions = FreeTextSuggester.Suggest(searcher, "new ", "body", new StandardAnalyser());

        Assert.Empty(suggestions);
    }

    [Fact]
    public void FreeTextSuggester_Suggest_NonPositiveTopN_ReturnsEmpty()
    {
        using var searcher = CreateSearcher(("new york", "city"), ("new forest", "park"));

        Assert.Equal(2, FreeTextSuggester.Suggest(searcher, "new ", "body", new StandardAnalyser(), topN: 5).Count);
        Assert.Single(FreeTextSuggester.Suggest(searcher, "new ", "body", new StandardAnalyser(), topN: 1));
        Assert.Empty(FreeTextSuggester.Suggest(searcher, "new ", "body", new StandardAnalyser(), topN: 0));
        Assert.Empty(FreeTextSuggester.Suggest(searcher, "new ", "body", new StandardAnalyser(), topN: -1));
    }

    private IndexSearcher CreateSearcher(params (string Body, string Category)[] documents)
    {
        var directory = new MMapDirectory(Path.Combine(_fixture.Path, $"suggest_{Guid.NewGuid():N}"));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            foreach (var (body, category) in documents)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", body));
                document.Add(new StringField("category", category));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        return new IndexSearcher(directory);
    }
}

using System.Threading;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Linq;

/// <summary>
/// End-to-end tests for the LINQ queryable layer. Indexes real documents,
/// queries via <see cref="LeanQueryable{TDocument}"/>, and verifies
/// scored results, stored-field roundtrips, and LINQ operator behaviour.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class LinqEndToEndTests : IClassFixture<TestDirectoryFixture>, IDisposable
{
    private readonly TestDirectoryFixture _fixture;
    private readonly List<(IndexSearcher Searcher, MMapDirectory Directory)> _ownedSearchers = [];

    public LinqEndToEndTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    #region Build an index with known documents

    private static readonly (string Title, string Status, int Year)[] Articles =
    [
        ("lean corpus search",       "active",   2025),
        ("fast indexing guide",      "active",   2024),
        ("native aot deployment",    "active",   2025),
        ("archived old manual",      "archived", 2020),
        ("benchmarking with bdn",    "active",   2024),
        ("compression codecs",       "draft",    2025),
        ("stored field roundtrip",   "active",   2023),
        ("geo spatial queries",      "active",   2024),
        ("hnsw vector search",       "draft",    2025),
        ("linq query overview",      "active",   2025),

    ];

    private static void AssertTitles(IQueryable<Article> query, params string[] titles)
        => Assert.Equal(titles, query.ToList().Select(a => a.Title!).Order(StringComparer.Ordinal));

    private static void IndexArticles(IndexWriter writer)
    {
        foreach (var (title, status, year) in Articles)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", title, stored: true));
            doc.Add(new StringField("status", status, stored: true));
            doc.Add(new NumericField("year", year, stored: true));
            writer.AddDocument(doc);
        }
    }

    private static readonly IFieldDescriptor TitleField  = new SimpleDescriptor("title",  FieldType.Text,    true, true, true);
    private static readonly IFieldDescriptor StatusField = new SimpleDescriptor("status", FieldType.String,  true, true, true);
    private static readonly IFieldDescriptor YearField   = new SimpleDescriptor("year",   FieldType.Numeric, true, true, true);

    private static readonly Func<string, IFieldDescriptor?> Resolver = name => name switch
    {
        "Title"  => TitleField,
        "Status" => StatusField,
        "Year"   => YearField,
        _ => null,
    };

    private sealed class Article
    {
        public string? Title { get; set; }
        public string? Status { get; set; }
        public int Year { get; set; }
    }

    private sealed class ArticleMap : LeanDocumentMap<Article>
    {
        public override string DocumentName => "article";
        public override bool StrictSchema => true;
        public override IReadOnlyList<LeanFieldBinding<Article>> Fields { get; } = new[]
        {
            new LeanFieldBinding<Article>("title",  FieldType.Text,    true, true, true),
            new LeanFieldBinding<Article>("status", FieldType.String,  true, true, true),
            new LeanFieldBinding<Article>("year",   FieldType.Numeric, true, true, true),
        };
        public override LeanDocument ToDocument(Article a) => throw new NotSupportedException();
        public override Article FromStoredDocument(StoredDocument d) => new()
        {
            Title  = d.GetFirst("title"),
            Status = d.GetFirst("status"),
            Year   = d.GetFirst("year") is { } s && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y) ? (int)y : 0,
        };
        public override IndexSchema CreateSchema(bool strict)
        {
            var s = new IndexSchema { StrictMode = strict };
            foreach (var f in Fields) s.Add(new FieldMapping(f.Name, f.FieldType) { IsStored = f.IsStored, IsIndexed = f.IsIndexed, IsRequired = f.IsRequired });
            return s;
        }
    }

    private LeanQueryable<Article> BuildQueryable(string testName)
    {
        var dir = new MMapDirectory(SubDir(testName));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        IndexArticles(writer);
        writer.Commit();

        var searcher = new IndexSearcher(dir);
        _ownedSearchers.Add((searcher, dir));
        var map = new ArticleMap();
        return map.AsQueryable(searcher, Resolver);
    }

    public void Dispose()
    {
        for (int i = _ownedSearchers.Count - 1; i >= 0; i--)
        {
            _ownedSearchers[i].Searcher.Dispose();
            _ownedSearchers[i].Directory.Dispose();
        }
        _ownedSearchers.Clear();
    }

    #endregion

    #region Where: single condition

    [Fact(DisplayName = "Where: a text field equals one of its words")]
    public void Where_TextEquality_ReturnsCorrectHits()
        => AssertTitles(BuildQueryable(nameof(Where_TextEquality_ReturnsCorrectHits)).Where(a => a.Title == "corpus"),
            "lean corpus search");

    [Fact(DisplayName = "Where: on string field returns correct hits")]
    public void Where_StringEquality_ReturnsCorrectHits()
        => AssertTitles(BuildQueryable(nameof(Where_StringEquality_ReturnsCorrectHits)).Where(a => a.Status == "active"),
            "benchmarking with bdn", "fast indexing guide", "geo spatial queries", "lean corpus search", "linq query overview", "native aot deployment", "stored field roundtrip");

    [Fact(DisplayName = "Where: numeric equality returns correct hits")]
    public void Where_NumericEquality_ReturnsCorrectHits()
        => AssertTitles(BuildQueryable(nameof(Where_NumericEquality_ReturnsCorrectHits)).Where(a => a.Year == 2025),
            "compression codecs", "hnsw vector search", "lean corpus search", "linq query overview", "native aot deployment");

    [Fact(DisplayName = "Where: numeric greater-than returns correct hits")]
    public void Where_NumericGreaterThan_ReturnsCorrectHits()
        => AssertTitles(BuildQueryable(nameof(Where_NumericGreaterThan_ReturnsCorrectHits)).Where(a => a.Year > 2024),
            "compression codecs", "hnsw vector search", "lean corpus search", "linq query overview", "native aot deployment");

    [Fact(DisplayName = "Where: numeric greater-than-or-equal returns inclusive hits")]
    public void Where_NumericGreaterThanOrEqual_ReturnsInclusiveHits()
        => AssertTitles(BuildQueryable(nameof(Where_NumericGreaterThanOrEqual_ReturnsInclusiveHits)).Where(a => a.Year >= 2024),
            "benchmarking with bdn", "compression codecs", "fast indexing guide", "geo spatial queries", "hnsw vector search", "lean corpus search", "linq query overview", "native aot deployment");

    [Fact(DisplayName = "Where: numeric less-than returns correct hits")]
    public void Where_NumericLessThan_ReturnsCorrectHits()
        => AssertTitles(BuildQueryable(nameof(Where_NumericLessThan_ReturnsCorrectHits)).Where(a => a.Year < 2024),
            "archived old manual", "stored field roundtrip");

    [Fact(DisplayName = "Where: numeric less-than-or-equal returns inclusive hits")]
    public void Where_NumericLessThanOrEqual_ReturnsInclusiveHits()
        => AssertTitles(BuildQueryable(nameof(Where_NumericLessThanOrEqual_ReturnsInclusiveHits)).Where(a => a.Year <= 2023),
            "archived old manual", "stored field roundtrip");

    #endregion

    #region Where: compound conditions

    [Fact(DisplayName = "Where: compound AndAlso returns correct intersection")]
    public void Where_AndAlso_ReturnsIntersection()
        => AssertTitles(BuildQueryable(nameof(Where_AndAlso_ReturnsIntersection)).Where(a => a.Status == "active" && a.Year == 2025),
            "lean corpus search", "linq query overview", "native aot deployment");

    [Fact(DisplayName = "Where: compound OrElse returns correct union")]
    public void Where_OrElse_ReturnsUnion()
        => AssertTitles(BuildQueryable(nameof(Where_OrElse_ReturnsUnion)).Where(a => a.Status == "archived" || a.Status == "draft"),
            "archived old manual", "compression codecs", "hnsw vector search");

    [Fact(DisplayName = "Where: chained Where calls produce intersection")]
    public void Where_Chained_ProducesIntersection()
        => AssertTitles(BuildQueryable(nameof(Where_Chained_ProducesIntersection)).Where(a => a.Status == "active").Where(a => a.Year > 2024),
            "lean corpus search", "linq query overview", "native aot deployment");

    #endregion

    #region LINQ operators

    [Fact(DisplayName = "First: returns single result")]
    public void First_ReturnsSingleResult()
    {
        var result = BuildQueryable(nameof(First_ReturnsSingleResult))
            .Where(a => a.Status == "archived")
            .First();

        Assert.Equal("archived", result.Status);
    }

    [Fact(DisplayName = "First: on empty sequence throws")]
    public void First_EmptySequence_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            BuildQueryable(nameof(First_EmptySequence_Throws))
                .Where(a => a.Status == "nonexistent")
                .First());
    }

    [Fact(DisplayName = "FirstOrDefault: on empty sequence returns default")]
    public void FirstOrDefault_EmptySequence_ReturnsDefault()
    {
        var result = BuildQueryable(nameof(FirstOrDefault_EmptySequence_ReturnsDefault))
            .Where(a => a.Status == "nonexistent")
            .FirstOrDefault();

        Assert.Null(result);
    }

    [Fact(DisplayName = "Single: returns sole result")]
    public void Single_ReturnsSoleResult()
    {
        var result = BuildQueryable(nameof(Single_ReturnsSoleResult))
            .Where(a => a.Status == "archived")
            .Single();

        Assert.Equal("archived", result.Status);
    }

    [Fact(DisplayName = "Single: on multiple results throws")]
    public void Single_MultipleResults_Throws()
    {
        var active = BuildQueryable(nameof(Single_MultipleResults_Throws))
            .Where(a => a.Status == "active");

        Assert.Equal(7, active.ToList().Count);
        Assert.Throws<InvalidOperationException>(() => active.Single());
    }

    [Fact(DisplayName = "Count: returns correct total hits")]
    public void Count_ReturnsCorrectTotal()
    {
        var articles = BuildQueryable(nameof(Count_ReturnsCorrectTotal));

        Assert.Equal(7, articles.Where(a => a.Status == "active").Count());
        Assert.Equal(2, articles.Where(a => a.Status == "draft").Count());
        Assert.Equal(0, articles.Where(a => a.Status == "missing").Count());
    }

    [Fact(DisplayName = "Count: with no predicate counts all documents")]
    public void Count_NoPredicate_CountsAll()
    {
        var count = BuildQueryable(nameof(Count_NoPredicate_CountsAll))
            .Count();

        Assert.Equal(10, count);
    }

    [Fact(DisplayName = "Any: returns true when results exist")]
    public void Any_WithResults_ReturnsTrue()
    {
        var any = BuildQueryable(nameof(Any_WithResults_ReturnsTrue))
            .Where(a => a.Status == "active")
            .Any();

        Assert.True(any);
    }

    [Fact(DisplayName = "Any: returns false when no results")]
    public void Any_NoResults_ReturnsFalse()
    {
        var any = BuildQueryable(nameof(Any_NoResults_ReturnsFalse))
            .Where(a => a.Status == "nonexistent")
            .Any();

        Assert.False(any);
    }

    [Fact(DisplayName = "Take: limits result count")]
    public void Take_LimitsResultCount()
    {
        var results = BuildQueryable(nameof(Take_LimitsResultCount))
            .Where(a => a.Status == "active")
            .Take(2)
            .ToList();

        Assert.Equal(2, results.Count);
    }

    [Fact(DisplayName = "Skip: offsets result set")]
    public void Skip_OffsetsResultSet()
    {
        var active = BuildQueryable(nameof(Skip_OffsetsResultSet)).Where(a => a.Status == "active");
        var all = active.ToList().Select(a => a.Title).ToList();

        Assert.Equal(7, all.Count);
        foreach (int skip in new[] { 0, 2, 6, 7, 8 })
            Assert.Equal(all.Skip(skip), active.Skip(skip).ToList().Select(a => a.Title));
    }

    [Fact(DisplayName = "Skip: deep pagination does not OOM")]
    public void Skip_DeepPagination_DoesNotOom()
    {
        // A huge skip with a small take should not allocate an enormous collector.
        var results = BuildQueryable(nameof(Skip_DeepPagination_DoesNotOom))
            .Where(a => a.Status == "active")
            .Skip(1_000_000)
            .Take(5)
            .ToList();

        // The skip exceeds index size, so result is empty — but we survived.
        Assert.Empty(results);
    }

    #endregion

    #region Select projection

    [Fact(DisplayName = "Select: projects to string property")]
    public void Select_ProjectsToStringProperty()
    {
        var titles = BuildQueryable(nameof(Select_ProjectsToStringProperty))
            .Where(a => a.Status == "draft")
            .Select(a => a.Title)
            .ToList();

        Assert.Equal(["compression codecs", "hnsw vector search"], titles.Order(StringComparer.Ordinal));
    }

    #endregion

    #region Stored-field roundtrip

    [Fact(DisplayName = "Materialised documents preserve stored fields")]
    public void Materialised_HasCorrectStoredFields()
    {
        var result = BuildQueryable(nameof(Materialised_HasCorrectStoredFields))
            .Where(a => a.Title == "codecs")
            .First();

        Assert.Equal(("compression codecs", "draft", 2025), (result.Title, result.Status, result.Year));
    }

    #endregion

    #region No results

    [Fact(DisplayName = "Where: no match returns empty list")]
    public void Where_NoMatch_ReturnsEmptyList()
    {
        var results = BuildQueryable(nameof(Where_NoMatch_ReturnsEmptyList))
            .Where(a => a.Title == "nonexistent absolutely")
            .ToList();

        Assert.Empty(results);
    }

    #endregion

    #region Match all

    [Fact(DisplayName = "ToList: without Where returns all documents")]
    public void ToList_NoWhere_ReturnsAll()
        => Assert.Equal(
            Articles.Order(),
            BuildQueryable(nameof(ToList_NoWhere_ReturnsAll)).ToList().Select(a => (a.Title!, a.Status!, a.Year)).Order());

    #endregion

    #region Contains / StartsWith / EndsWith

    [Fact(DisplayName = "Contains: matches part of a word")]
    public void Contains_MatchesSubstring()
        => AssertTitles(BuildQueryable(nameof(Contains_MatchesSubstring)).Where(a => a.Title!.Contains("ecto")),
            "hnsw vector search");

    [Fact(DisplayName = "StartsWith: matches the start of a word")]
    public void StartsWith_MatchesPrefix()
        => AssertTitles(BuildQueryable(nameof(StartsWith_MatchesPrefix)).Where(a => a.Title!.StartsWith("quer")),
            "geo spatial queries", "linq query overview");

    [Fact(DisplayName = "EndsWith: matches the end of a word")]
    public void EndsWith_MatchesSuffix()
        => AssertTitles(BuildQueryable(nameof(EndsWith_MatchesSuffix)).Where(a => a.Title!.EndsWith("earch")),
            "hnsw vector search", "lean corpus search");

    #endregion

    #region Last / LastOrDefault

    [Fact(DisplayName = "Last: returns final matching document")]
    public void Last_ReturnsFinalResult()
    {
        var ordered = BuildQueryable(nameof(Last_ReturnsFinalResult)).Where(a => a.Status == "active").OrderBy(a => a.Year);

        // Three active articles are from 2025. The last one is the last that the same query lists.
        Assert.Equal("linq query overview", ordered.ToList()[^1].Title);
        Assert.Equal("linq query overview", ordered.Last().Title);
    }

    [Fact(DisplayName = "Last: on empty sequence throws")]
    public void Last_EmptySequence_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            BuildQueryable(nameof(Last_EmptySequence_Throws))
                .Where(a => a.Status == "nonexistent")
                .Last());
    }

    [Fact(DisplayName = "LastOrDefault: on empty returns default")]
    public void LastOrDefault_EmptySequence_ReturnsDefault()
    {
        var result = BuildQueryable(nameof(LastOrDefault_EmptySequence_ReturnsDefault))
            .Where(a => a.Status == "nonexistent")
            .LastOrDefault();

        Assert.Null(result);
    }

    #endregion

    #region ElementAt / ElementAtOrDefault

    [Fact(DisplayName = "ElementAt: returns correct element")]
    public void ElementAt_ReturnsCorrectElement()
    {
        var ordered = BuildQueryable(nameof(ElementAt_ReturnsCorrectElement)).Where(a => a.Status == "active").OrderBy(a => a.Year);
        string?[] expected =
        [
            "stored field roundtrip", "fast indexing guide", "benchmarking with bdn", "geo spatial queries",
            "lean corpus search", "native aot deployment", "linq query overview",
        ];

        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], ordered.ElementAt(i).Title);
    }

    [Fact(DisplayName = "ElementAt: out of range throws")]
    public void ElementAt_OutOfRange_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BuildQueryable(nameof(ElementAt_OutOfRange_Throws))
                .Where(a => a.Status == "active")
                .ElementAt(99));
    }

    [Fact(DisplayName = "ElementAt: negative index throws")]
    public void ElementAt_NegativeIndex_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BuildQueryable(nameof(ElementAt_NegativeIndex_Throws))
                .Where(a => a.Status == "active")
                .ElementAt(-1));
    }

    [Fact(DisplayName = "ElementAtOrDefault: out of range returns default")]
    public void ElementAtOrDefault_OutOfRange_ReturnsDefault()
    {
        var result = BuildQueryable(nameof(ElementAtOrDefault_OutOfRange_ReturnsDefault))
            .Where(a => a.Status == "active")
            .ElementAtOrDefault(99);

        Assert.Null(result);
    }

    [Fact(DisplayName = "ElementAtOrDefault: negative index returns default")]
    public void ElementAtOrDefault_NegativeIndex_ReturnsDefault()
    {
        var result = BuildQueryable(nameof(ElementAtOrDefault_NegativeIndex_ReturnsDefault))
            .Where(a => a.Status == "active")
            .ElementAtOrDefault(-5);

        Assert.Null(result);
    }

    #endregion

    #region SearchOptions / CancellationToken

    [Fact(DisplayName = "SearchOptions: timeout does not throw when time is sufficient")]
    public void SearchOptions_Timeout_DoesNotThrow()
    {
        var dir = new MMapDirectory(SubDir(nameof(SearchOptions_Timeout_DoesNotThrow)));
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            IndexArticles(writer);
            writer.Commit();
        }
        using var searcher = new IndexSearcher(dir);
        var map = new ArticleMap();

        var queryable = map.AsQueryable(searcher, Resolver,
            new SearchOptions { Timeout = TimeSpan.FromSeconds(30) });

        var results = queryable.Where(a => a.Status == "active").ToList();
        Assert.NotEmpty(results);
    }

    [Fact(DisplayName = "SearchOptions: cancelled token throws")]
    public void SearchOptions_CancelledToken_Throws()
    {
        var dir = new MMapDirectory(SubDir(nameof(SearchOptions_CancelledToken_Throws)));
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            IndexArticles(writer);
            writer.Commit();
        }
        using var searcher = new IndexSearcher(dir);
        var map = new ArticleMap();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var queryable = map.AsQueryable(searcher, Resolver,
            new SearchOptions { CancellationToken = cts.Token });

        // A list with some of the matches would look like the whole answer.
        Assert.Throws<OperationCanceledException>(() => queryable.Where(a => a.Status == "active").ToList());
    }

    #endregion

    #region Contains with StringComparison

    [Fact(DisplayName = "Contains: with StringComparison.Ordinal")]
    public void Contains_WithStringComparison_Works()
    {
        var results = BuildQueryable(nameof(Contains_WithStringComparison_Works))
            .Where(a => a.Title!.Contains("linq", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(results);
    }

    #endregion

    #region Field pre-selection

    #endregion

    #region IFieldDescriptor stub

    private sealed class SimpleDescriptor : IFieldDescriptor
    {
        public string Name { get; }
        public FieldType FieldType { get; }
        public bool IsStored { get; }
        public bool IsIndexed { get; }
        public bool IsRequired { get; }

        public SimpleDescriptor(string name, FieldType fieldType, bool isStored, bool isIndexed, bool isRequired)
        {
            Name = name;
            FieldType = fieldType;
            IsStored = isStored;
            IsIndexed = isIndexed;
            IsRequired = isRequired;
        }
    }

    #endregion

    #region Contains collection size limits

    [Fact(DisplayName = "Contains: an array of up to 10,000 values is accepted")]
    public void Contains_OversizedArray_Throws()
    {
        var q = BuildQueryable(nameof(Contains_OversizedArray_Throws));
        int[] largest = [.. Enumerable.Range(2024, 10_000)];
        int[] tooLarge = [.. largest, 1];

        Assert.Equal(8, q.Where(a => largest.Contains(a.Year)).ToList().Count);
        var ex = Assert.Throws<NotSupportedException>(() => q.Where(a => tooLarge.Contains(a.Year)).ToList());
        Assert.Contains("10,000", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Contains: a List<T> of up to 10,000 values is accepted")]
    public void Contains_OversizedList_Throws()
    {
        var q = BuildQueryable(nameof(Contains_OversizedList_Throws));
        List<string> largest = ["draft", .. Enumerable.Range(1, 9_999).Select(i => $"term-{i}")];
        List<string> tooLarge = [.. largest, "one more"];

        Assert.Equal(2, q.Where(a => largest.Contains(a.Status!)).ToList().Count);
        var ex = Assert.Throws<NotSupportedException>(() => q.Where(a => tooLarge.Contains(a.Status!)).ToList());
        Assert.Contains("10,000", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Contains: non-constant enumerable rejected")]
    public void Contains_NonConstantEnumerable_Rejected()
    {
        var q = BuildQueryable(nameof(Contains_NonConstantEnumerable_Rejected));

        var ex = Assert.Throws<NotSupportedException>(() =>
            q.Where(a => InfiniteInts().Contains(a.Year)).ToList());
        Assert.Contains("constant value", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Contains: non-constant string enumerable rejected")]
    public void Contains_NonConstantStringEnumerable_Rejected()
    {
        var q = BuildQueryable(nameof(Contains_NonConstantStringEnumerable_Rejected));

        var ex = Assert.Throws<NotSupportedException>(() =>
            q.Where(a => InfiniteStrings().Contains(a.Status!)).ToList());
        Assert.Contains("constant value", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Contains: collection at the limit succeeds")]
    public void Contains_AtLimit_Succeeds()
    {
        var q = BuildQueryable(nameof(Contains_AtLimit_Succeeds));
        var ids = Enumerable.Range(1, 10_000).ToArray();
        // Should not throw — 10_000 is exactly at the limit.
        var results = q.Where(a => ids.Contains(a.Year)).ToList();
        Assert.Equal(10, results.Count);
    }

    private static IEnumerable<int> InfiniteInts()
    {
        int i = 0;
        while (true) yield return i++;
    }

    private static IEnumerable<string> InfiniteStrings()
    {
        int i = 0;
        while (true) yield return $"s{i++}";
    }

    #endregion
}

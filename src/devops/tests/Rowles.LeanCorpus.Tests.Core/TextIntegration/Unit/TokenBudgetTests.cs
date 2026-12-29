using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core;

/// <summary>
/// Contains unit tests for Token Budget.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.TextIntegration)]
public sealed class TokenBudgetTests : IClassFixture<TestDirectoryFixture>
{
    private readonly string _path;

    public TokenBudgetTests(TestDirectoryFixture fixture) => _path = fixture.Path;

    /// <summary>
    /// Verifies the Truncate: Limits Tokens To Configured Budget scenario.
    /// </summary>
    [Fact(DisplayName = "Truncate: Limits Tokens To Configured Budget")]
    public void Truncate_LimitsTokensToConfiguredBudget()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(Truncate_LimitsTokensToConfiguredBudget));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var config = new IndexWriterConfig
        {
            MaxTokensPerDocument = 3,
            TokenBudgetPolicy = TokenBudgetPolicy.Truncate
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "one two three four five six"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        // Act — search for a term that would only exist beyond the budget
        using var searcher = new IndexSearcher(mmap);
        var hitsFour = searcher.Search(new TermQuery("body", "four"), 10, TestContext.Current.CancellationToken);
        var hitsOne = searcher.Search(new TermQuery("body", "one"), 10, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(0, hitsFour.TotalHits);
        Assert.Equal(1, hitsOne.TotalHits);
        Assert.Equal(["one", "two", "three"], "one two three four five six".Split(' ')
            .Where(word => searcher.Search(new TermQuery("body", word), 10, TestContext.Current.CancellationToken).TotalHits == 1));
    }

    /// <summary>
    /// Verifies the Reject: Throws When Budget Exceeded scenario.
    /// </summary>
    [Fact(DisplayName = "Reject: Throws When Budget Exceeded")]
    public void Reject_ThrowsWhenBudgetExceeded()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(Reject_ThrowsWhenBudgetExceeded));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var config = new IndexWriterConfig
        {
            MaxTokensPerDocument = 2,
            TokenBudgetPolicy = TokenBudgetPolicy.Reject
        };
        using var writer = new IndexWriter(mmap, config);

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "one two three"));

        // Exactly at the budget is accepted.
        var atBudget = new LeanDocument();
        atBudget.Add(new TextField("body", "one two"));
        writer.AddDocument(atBudget);

        // Act & Assert
        var ex = Assert.Throws<TokenBudgetExceededException>(
            () => writer.AddDocument(doc));
        Assert.Equal(2, ex.Budget);
        Assert.True(ex.TokenCount > 2);
    }

    /// <summary>
    /// Verifies that rejecting one document does not make the writer unusable.
    /// </summary>
    [Fact(DisplayName = "Reject: Writer Remains Usable After Rejected Document")]
    public void Reject_WriterRemainsUsableAfterRejectedDocument()
    {
        var dir = Path.Combine(_path, nameof(Reject_WriterRemainsUsableAfterRejectedDocument));
        Directory.CreateDirectory(dir);
        using var mmap = new MMapDirectory(dir);
        using var writer = new IndexWriter(mmap, new IndexWriterConfig
        {
            MaxTokensPerDocument = 2,
            TokenBudgetPolicy = TokenBudgetPolicy.Reject
        });

        var rejected = new LeanDocument();
        rejected.Add(new TextField("body", "one two three"));
        Assert.Throws<TokenBudgetExceededException>(() => writer.AddDocument(rejected));

        var accepted = new LeanDocument();
        accepted.Add(new TextField("body", "one two"));
        writer.AddDocument(accepted);
        writer.Commit();

        using var searcher = new IndexSearcher(mmap);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "one"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "three"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the span analysis path rejects before indexing when the budget is exceeded.
    /// </summary>
    [Fact(DisplayName = "Reject: Span Analysis Throws When Budget Exceeded")]
    public void Reject_SpanAnalysis_ThrowsWhenBudgetExceeded()
    {
        var dir = Path.Combine(_path, nameof(Reject_SpanAnalysis_ThrowsWhenBudgetExceeded));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var config = new IndexWriterConfig
        {
            DefaultAnalyser = new Analyser(new NGramTokeniser(2, 2)),
            MaxTokensPerDocument = 1,
            TokenBudgetPolicy = TokenBudgetPolicy.Reject
        };
        using var writer = new IndexWriter(mmap, config);

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "abc"));

        // One two-character gram is exactly the budget and is accepted.
        var atBudget = new LeanDocument();
        atBudget.Add(new TextField("body", "ab"));
        writer.AddDocument(atBudget);

        var ex = Assert.Throws<TokenBudgetExceededException>(
            () => writer.AddDocument(doc));
        Assert.Equal(1, ex.Budget);
        Assert.Equal(2, ex.TokenCount);
    }

    /// <summary>
    /// Verifies the span analysis path truncates tokens at the configured budget.
    /// </summary>
    [Fact(DisplayName = "Truncate: Span Analysis Limits Tokens To Budget")]
    public void Truncate_SpanAnalysis_LimitsTokensToBudget()
    {
        var dir = Path.Combine(_path, nameof(Truncate_SpanAnalysis_LimitsTokensToBudget));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var config = new IndexWriterConfig
        {
            DefaultAnalyser = new Analyser(new NGramTokeniser(2, 2)),
            MaxTokensPerDocument = 1,
            TokenBudgetPolicy = TokenBudgetPolicy.Truncate
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "abc"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var first = searcher.Search(new TermQuery("body", "ab"), 10, TestContext.Current.CancellationToken);
        var second = searcher.Search(new TermQuery("body", "bc"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, first.TotalHits);
        Assert.Equal(0, second.TotalHits);
    }

    /// <summary>
    /// Verifies the Warn: Allows All Tokens Through Without Throwing scenario.
    /// </summary>
    [Fact(DisplayName = "Warn: Allows All Tokens Through Without Throwing")]
    public void Warn_AllowsAllTokensThroughWithoutThrowing()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(Warn_AllowsAllTokensThroughWithoutThrowing));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var config = new IndexWriterConfig
        {
            MaxTokensPerDocument = 2,
            TokenBudgetPolicy = TokenBudgetPolicy.Warn
        };

        using (var writer = new IndexWriter(mmap, config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "one two three four"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        // Act — all tokens should be indexed
        using var searcher = new IndexSearcher(mmap);
        var hits = searcher.Search(new TermQuery("body", "four"), 10, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, hits.TotalHits);
        Assert.All("one two three four".Split(' '), word => Assert.Equal(1, searcher.Search(new TermQuery("body", word), 10, TestContext.Current.CancellationToken).TotalHits));
    }

    /// <summary>
    /// Verifies the Zero Budget: Means Unlimited scenario.
    /// </summary>
    [Fact(DisplayName = "Zero Budget: Means Unlimited")]
    public void ZeroBudget_MeansUnlimited()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(ZeroBudget_MeansUnlimited));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);
        var config = new IndexWriterConfig { MaxTokensPerDocument = 0 };

        using (var writer = new IndexWriter(mmap, config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "a b c d e f g h i j"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var hits = searcher.Search(new TermQuery("body", "j"), 10, TestContext.Current.CancellationToken);

        // Assert — all tokens indexed
        Assert.Equal(1, hits.TotalHits);
        // "a" and "i" are stop words.
        Assert.All("bcdefghj", letter => Assert.Equal(1, searcher.Search(new TermQuery("body", letter.ToString()), 10, TestContext.Current.CancellationToken).TotalHits));
    }

    /// <summary>
    /// Verifies the Truncate: Values Of One Field Share The Limit scenario.
    /// </summary>
    [Fact(DisplayName = "Truncate: Values Of One Field Share The Limit")]
    public void Truncate_ValuesOfOneFieldShareTheLimit()
    {
        using var directory = new MMapDirectory(Path.Combine(_path, nameof(Truncate_ValuesOfOneFieldShareTheLimit)));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MaxTokensPerDocument = 3 }))
        {
            // The second document has the limit to itself.
            for (int i = 0; i < 2; i++)
                writer.AddDocument(Values(("body", "red green"), ("title", "red green"), ("body", "blue yellow"), ("body", "white")));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Count(new TermQuery("body", "green")));
        Assert.Equal(2, searcher.Count(new TermQuery("body", "blue")));
        Assert.Equal(0, searcher.Count(new TermQuery("body", "yellow")));
        Assert.Equal(0, searcher.Count(new TermQuery("body", "white")));
        Assert.Equal(2, searcher.Count(new TermQuery("title", "green")));
    }

    /// <summary>
    /// Verifies the Reject: Values Of One Field Share The Limit scenario.
    /// </summary>
    [Fact(DisplayName = "Reject: Values Of One Field Share The Limit")]
    public void Reject_ValuesOfOneFieldShareTheLimit()
    {
        using var directory = new MMapDirectory(Path.Combine(_path, nameof(Reject_ValuesOfOneFieldShareTheLimit)));
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MaxTokensPerDocument = 3,
            TokenBudgetPolicy = TokenBudgetPolicy.Reject
        });

        writer.AddDocument(Values(("body", "red green"), ("title", "red green blue"), ("body", "blue")));
        writer.AddDocument(Values(("body", "red green blue")));
        var exception = Assert.Throws<TokenBudgetExceededException>(
            () => writer.AddDocument(Values(("body", "red green"), ("title", "red"), ("body", "blue yellow"))));
        Assert.Contains("4", exception.Message, StringComparison.Ordinal);
        writer.Commit();

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Count(new TermQuery("body", "blue")));
    }

    private static LeanDocument Values(params (string Field, string Text)[] values)
    {
        var document = new LeanDocument();
        foreach (var (field, text) in values)
            document.Add(new TextField(field, text));
        return document;
    }
}

using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Validating a commit reads all of its files, so a manager does it once for each searcher it opens.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearcherManagerValidationTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Searcher Manager: Opening Validates The Commit Once")]
    public void Opening_ValidatesTheCommitOnce()
    {
        using var directory = new MMapDirectory(Path.Combine(fixture.Path, nameof(Opening_ValidatesTheCommitOnce)));
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        AddAndCommit(writer);

        SearcherManager? manager = null;
        try
        {
            Assert.Equal(1, CountValidations(() => manager = CreateManager(directory)));
            AssertSearches(manager!, expectedHits: 1);
        }
        finally
        {
            manager?.Dispose();
        }
    }

    [Fact(DisplayName = "Searcher Manager: Refreshing Validates A New Commit Once")]
    public void Refreshing_ValidatesANewCommitOnce()
    {
        using var directory = new MMapDirectory(Path.Combine(fixture.Path, nameof(Refreshing_ValidatesANewCommitOnce)));
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        AddAndCommit(writer);
        using var manager = CreateManager(directory);

        AddAndCommit(writer);
        bool refreshed = false;

        Assert.Equal(1, CountValidations(() => refreshed = manager.MaybeRefresh()));
        Assert.True(refreshed);
        AssertSearches(manager, expectedHits: 2);
        Assert.Equal(0, CountValidations(() => manager.MaybeRefresh()));
    }

    [Fact(DisplayName = "Searcher Manager: An Empty Directory Opens And Then Finds The First Commit")]
    public void EmptyDirectory_OpensThenFindsTheFirstCommit()
    {
        using var directory = new MMapDirectory(Path.Combine(fixture.Path, nameof(EmptyDirectory_OpensThenFindsTheFirstCommit)));
        using var manager = CreateManager(directory);
        AssertSearches(manager, expectedHits: 0);

        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        AddAndCommit(writer);

        Assert.True(manager.MaybeRefresh());
        AssertSearches(manager, expectedHits: 1);
    }

    private static SearcherManager CreateManager(MMapDirectory directory)
        => new(directory, new SearcherManagerConfig { RefreshInterval = TimeSpan.FromHours(1) });

    private static void AddAndCommit(IndexWriter writer)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", "alpha"));
        writer.AddDocument(document);
        writer.Commit();
    }

    private static void AssertSearches(SearcherManager manager, int expectedHits)
    {
        using var lease = manager.AcquireLease();
        Assert.Equal(expectedHits, lease.Searcher.Search(new TermQuery("body", "alpha"), 10).TotalHits);
        Assert.Equal(lease.Searcher.CommitGeneration, lease.CommitGeneration);
    }

    private static int CountValidations(Action action)
    {
        const string SourceName = "Rowles.LeanCorpus.Tests.SearcherManagerValidation";
        using var source = new ActivitySource(SourceName);
        int validations = 0;
        ActivityTraceId trace = default;
        using var listener = new ActivityListener
        {
            ShouldListenTo = static candidate => candidate.Name is "Rowles.LeanCorpus" or SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == LeanCorpusActivitySource.Recovery && activity.TraceId == trace)
                    Interlocked.Increment(ref validations);
            }
        };
        ActivitySource.AddActivityListener(listener);
        using (var parent = source.StartActivity("count-validations"))
        {
            trace = parent!.TraceId;
            action();
        }

        return validations;
    }
}

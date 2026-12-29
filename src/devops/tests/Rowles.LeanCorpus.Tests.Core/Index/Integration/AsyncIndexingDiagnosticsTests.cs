using System.Globalization;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Opt-in async indexing counters. The counters are process-wide, so these tests run while no
/// other test indexes, and their counts are exact.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Collection(AsyncIndexingDiagnosticsCollection.Name)]
public sealed class AsyncIndexingDiagnosticsTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public AsyncIndexingDiagnosticsTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static LeanDocument[] MakeDocs(int count) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", i.ToString(CultureInfo.InvariantCulture)));
            doc.Add(new TextField("body", "counted async document"));
            return doc;
        }).ToArray();

    [Fact(DisplayName = "Async Indexing Diagnostics: Disabled By Default")]
    public async Task Diagnostics_WithoutScopeRecordNothing()
    {
        Assert.False(AsyncIndexingDiagnostics.IsEnabled);
        Assert.Equal(0, AsyncIndexingDiagnostics.TimestampIfEnabled());
        AsyncIndexingDiagnosticsSnapshot before = AsyncIndexingDiagnostics.GetSnapshot();
        using var dir = new MMapDirectory(SubDir(nameof(Diagnostics_WithoutScopeRecordNothing)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 10, DurableCommits = false });
        await writer.AddDocumentsAsync(MakeDocs(25), TestContext.Current.CancellationToken);
        writer.Commit();
        Assert.Equal(before, AsyncIndexingDiagnostics.GetSnapshot());
    }

    [Fact(DisplayName = "Async Indexing Diagnostics: Scope Counts Admissions, Snapshots And Commits")]
    public async Task Diagnostics_ScopeCountsAdmissionsSnapshotsAndCommits()
    {
        using var dir = new MMapDirectory(SubDir(nameof(Diagnostics_ScopeCountsAdmissionsSnapshotsAndCommits)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 10, DurableCommits = false });
        var docs = MakeDocs(25);

        using (AsyncIndexingDiagnostics.BeginMeasurement())
        {
            Assert.True(AsyncIndexingDiagnostics.IsEnabled);
            AsyncIndexingDiagnostics.Reset();

            await writer.AddDocumentAsync(docs[0], TestContext.Current.CancellationToken);
            await writer.AddDocumentsAsync(docs[1..], TestContext.Current.CancellationToken);
            writer.Commit();

            var snapshot = AsyncIndexingDiagnostics.GetSnapshot();
            Assert.Equal((2L, 25L, 24L, 2L), (snapshot.QueueAdmissions, snapshot.AdmittedDocuments, snapshot.MaximumCommandDocuments, snapshot.CompletedCommands));
            Assert.Equal((3L, 25L, 3L, 1L, 3L),
                (snapshot.FlushSnapshots, snapshot.FlushSnapshotDocuments, snapshot.PublishedSegments, snapshot.Commits, snapshot.LastCommittedSegmentCount));
        }

        Assert.False(AsyncIndexingDiagnostics.IsEnabled);
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AsyncIndexingDiagnosticsCollection
{
    public const string Name = "Process-wide indexing counters";
}

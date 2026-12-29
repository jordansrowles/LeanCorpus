using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>
/// After a refresh the new searcher keeps what the old one loaded of the segments that did not change. It must still give
/// the answers of a searcher that loaded everything itself, and close every file in the end.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class RefreshReuseTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] s_words = ["leeds", "york", "bath", "ely", "truro"];

    private static readonly Query[] s_queries =
    [
        new MatchAllDocsQuery(), .. s_words.Select(static word => new TermQuery("body", word)),
        new PhraseQuery("body", "leeds", "york"), new PrefixQuery("body", "y"),
        new RangeQuery("price", 20, 70), new Int64RangeQuery("stock", 10, 60), new RangeQuery("prices", 10, 40), new Int64RangeQuery("wholes", 10, 40),
        new BooleanQuery.Builder().Add(new TermQuery("body", "bath"), Occur.Must).Add(new RangeQuery("price", 0, 50), Occur.Must).Build(),
    ];

    [Theory(DisplayName = "Refresh: Segments that did not change are not loaded again, with or without deletions")]
    [InlineData(false)]
    [InlineData(true)]
    public void UnchangedSegments_AreNotLoadedAgain(bool compound)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance, UseCompoundFile = compound });
        for (int id = 0; id < 3; id++)
        {
            writer.AddDocument(Document(id, "leeds york"));
            writer.Commit();
        }

        using var manager = new SearcherManager(directory, Config());
        var first = manager.Acquire();
        Assert.Equal([0, 1, 2], Ids(first, new TermQuery("body", "leeds")));
        Assert.Equal(3, first.LoadedSegmentReaderCount);

        writer.AddDocument(Document(3, "leeds"));
        writer.DeleteDocuments(new TermQuery("id", "1"));
        writer.Commit();
        Assert.True(manager.MaybeRefresh());
        var second = manager.Acquire();
        Assert.NotSame(first, second);
        Assert.Equal(3, second.CachedSegmentReaderCount);
        Assert.Equal([0, 2, 3], Ids(second, new TermQuery("body", "leeds")));
        Assert.Equal(1, second.LoadedSegmentReaderCount); // The new segment only.
        Assert.Equal(3, second.Count(new MatchAllDocsQuery()));

        // The old searcher keeps its own view, and can go before or after the new one.
        Assert.Equal([0, 1, 2], Ids(first, new TermQuery("body", "leeds")));
        manager.Release(first);
        Assert.Equal([0, 2, 3], Ids(second, new TermQuery("body", "leeds")));
        Assert.Throws<ObjectDisposedException>(() => Ids(first, new TermQuery("body", "leeds")));
        manager.Release(second);
    }

    [Theory(DisplayName = "Refresh: Random changes give the answers of a searcher that loads everything itself")]
    [InlineData(1, false, 256)]
    [InlineData(2, true, 256)]
    [InlineData(3, false, 2)]
    [InlineData(4, true, 1)]
    public void RandomChanges_GiveTheSameAnswers(int seed, bool compound, int cachedSegments)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = compound, MaxBufferedDocs = 6, MergePolicy = seed % 2 == 0 ? NoMergePolicy.Instance : new TieredMergePolicy() });
        writer.AddDocument(Document(0, "leeds"));
        writer.Commit();
        using var manager = new SearcherManager(directory, Config(cachedSegments));
        var kept = new Queue<(IndexSearcher Searcher, string[] Answers)>();
        int next = 1;
        try
        {
            for (int round = 0; round < 40; round++)
            {
                for (int i = random.Next(1, 9); i > 0; i--)
                {
                    switch (random.Next(6))
                    {
                        case 0: writer.DeleteDocuments(new TermQuery("id", $"{random.Next(next)}")); break;
                        case 1: writer.UpdateDocument("id", $"{random.Next(next)}", Document(next, Text(random))); next++; break;
                        case 2 when round % 10 == 9: writer.ForceMerge(1); break;
                        default: writer.AddDocument(Document(next++, Text(random))); break;
                    }
                }

                writer.Commit();
                manager.MaybeRefresh();
                var searcher = manager.Acquire();
                string[] answers = [];
                try
                {
                    answers = Answers(searcher);
                    using var fresh = new IndexSearcher(directory);
                    Assert.Equal(Answers(fresh), answers);
                }
                finally
                {
                    kept.Enqueue((searcher, answers));
                }

                // Some searchers stay open over several refreshes, and still answer as they did.
                while (kept.Count > random.Next(1, 5))
                {
                    var (old, before) = kept.Peek();
                    Assert.Equal(before, Answers(old));
                    manager.Release(kept.Dequeue().Searcher);
                }
            }
        }
        finally
        {
            // The directory waits for every searcher, also when the test has failed.
            while (kept.TryDequeue(out var last))
                manager.Release(last.Searcher);
        }
    }

    [Fact(DisplayName = "Refresh: Searches that run while the searcher is replaced finish with their own answers")]
    public async Task SearchesDuringRefresh_KeepTheirAnswers()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 4 });
        for (int id = 0; id < 20; id++)
            writer.AddDocument(Document(id, "leeds york"));
        writer.Commit();
        using var manager = new SearcherManager(directory, Config());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task[] searches = [.. Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                manager.UsingSearcher(static searcher =>
                {
                    // Every document has the word, so both counts belong to one commit.
                    int all = searcher.Count(new MatchAllDocsQuery());
                    Assert.Equal(all, searcher.Search(new TermQuery("body", "leeds"), 1_000).TotalHits);
                    Assert.Equal(all, searcher.Search(new RangeQuery("price", 0, 1_000_000), 1_000).TotalHits);
                    return all;
                });
            }
        }, TestContext.Current.CancellationToken))];
        try
        {
            for (int id = 20; id < 140; id++)
            {
                writer.AddDocument(Document(id, "leeds"));
                if (id % 3 == 0)
                    writer.DeleteDocuments(new TermQuery("id", $"{id - 20}"));
                writer.Commit();
                manager.MaybeRefresh();
            }
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Task.WhenAll(searches);
    }

    [Fact(DisplayName = "Refresh: Files of a segment that was merged away are deleted when the last searcher closes")]
    public void MergedSegments_AreDeletedWhenTheLastSearcherCloses()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Document(0, "leeds"));
        writer.Commit();
        using var manager = new SearcherManager(directory, Config());
        var held = new List<IndexSearcher>();
        for (int id = 1; id < 4; id++)
        {
            held.Add(manager.Acquire());
            Assert.Equal(id, Ids(held[^1], new TermQuery("body", "leeds")).Length);
            writer.AddDocument(Document(id, "leeds"));
            writer.Commit();
            Assert.True(manager.MaybeRefresh());
        }

        string first = Path.Combine(directory.DirectoryPath, "seg_0.dic");
        writer.ForceMerge(1);
        Assert.True(manager.MaybeRefresh());
        // All of them hold the state of the first segment. Release them in an order of their own.
        foreach (int index in new[] { 1, 0, 2 })
        {
            Assert.True(File.Exists(first));
            Assert.Equal(index + 1, Ids(held[index], new TermQuery("body", "leeds")).Length);
            manager.Release(held[index]);
        }

        Assert.False(File.Exists(first));
        Assert.Equal(4, manager.UsingSearcher(static searcher => searcher.Count(new TermQuery("body", "leeds"))));
    }

    [Fact(DisplayName = "Refresh: An index written again in the same folder is loaded again")]
    public void IndexWrittenAgain_IsLoadedAgain()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows does not let anyone delete the files of an open searcher.
        using var directory = NewDirectory();
        Write("leeds", commits: 1);
        using var manager = new SearcherManager(directory, Config());
        Assert.Equal(1, manager.UsingSearcher(static searcher => searcher.Search(new TermQuery("body", "leeds"), 10).TotalHits));
        uint? checksum = SegmentInfo.ReadFrom(Path.Combine(directory.DirectoryPath, "seg_0.seg")).MetadataChecksum;

        foreach (string file in Directory.GetFiles(directory.DirectoryPath))
            File.Delete(file);
        Write("truro", commits: 2);
        // Words of the same length give a segment of the same name and with the same metadata.
        Assert.Equal(checksum, SegmentInfo.ReadFrom(Path.Combine(directory.DirectoryPath, "seg_0.seg")).MetadataChecksum);

        Assert.True(manager.MaybeRefresh());
        Assert.Equal(0, manager.UsingSearcher(static searcher => searcher.Search(new TermQuery("body", "leeds"), 10).TotalHits));
        Assert.Equal(2, manager.UsingSearcher(static searcher => searcher.Search(new TermQuery("body", "truro"), 10).TotalHits));

        void Write(string word, int commits)
        {
            using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance });
            for (int id = 0; id < commits; id++)
            {
                writer.AddDocument(Document(id, word));
                writer.Commit();
            }
        }
    }

    [Fact(DisplayName = "Refresh: A file that could not be opened before is tried again")]
    public void FailedFile_IsTriedAgain()
    {
        // Faults are only allowed in the folder of the fault tests.
        using var directory = new MMapDirectory(Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("chaos"), $"refresh-{Guid.NewGuid():N}"));
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Document(30, "leeds"));
        writer.Commit();
        using var manager = new SearcherManager(directory, Config());
        // The document's first value is in this file only, so without the file a range does not find it.
        var first = new RangeQuery("prices", 29, 31);
        using (new StorageFaultPlan(directory.DirectoryPath, new StorageRule(FileOperation.Open, StorageEffect.Fail, ".bkd")))
            Assert.Empty(manager.UsingSearcher(searcher => Ids(searcher, first)));
        Assert.Empty(manager.UsingSearcher(searcher => Ids(searcher, first)));

        writer.AddDocument(Document(31, "york"));
        writer.Commit();
        Assert.True(manager.MaybeRefresh());
        Assert.Equal([30, 31], manager.UsingSearcher(searcher => Ids(searcher, first)));
    }

    #region Helpers

    private static SearcherManagerConfig Config(int cachedSegments = 256) => new()
    {
        RefreshInterval = TimeSpan.FromHours(1),
        SearcherConfig = new IndexSearcherConfig { MaxCachedSegmentReaders = cachedSegments },
    };

    private MMapDirectory NewDirectory() => new(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));

    private static string Text(Random random)
        => string.Join(' ', Enumerable.Range(0, random.Next(1, 6)).Select(_ => s_words[random.Next(s_words.Length)]));

    private static LeanDocument Document(int id, string text)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{id}", stored: true));
        document.Add(new TextField("body", text));
        document.Add(new NumericField("price", id));
        document.Add(new Int64Field("stock", id));
        document.Add(new NumericField("prices", id));
        document.Add(new NumericField("prices", id + 15.5));
        document.Add(new Int64Field("wholes", id));
        document.Add(new Int64Field("wholes", id + 15));
        return document;
    }

    private static int[] Ids(IndexSearcher searcher, Query query)
        => [.. searcher.Search(query, 1_000).ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture)).Order()];

    /// <summary>Every query's documents, scores and total, and a sorted page.</summary>
    private static string[] Answers(IndexSearcher searcher) =>
    [
        .. s_queries.Select(query =>
        {
            var results = searcher.Search(query, 1_000);
            return $"{results.TotalHits}: {string.Join(' ', results.ScoreDocs.Select(static hit => $"{hit.DocId}={hit.Score:R}"))}";
        }),
        string.Join(' ', searcher.Search(new MatchAllDocsQuery(), 20, SortField.Numeric("price", descending: true)).ScoreDocs.Select(static hit => hit.DocId)),
        $"{searcher.Stats.LiveDocCount} of {searcher.Stats.TotalDocCount}",
    ];

    #endregion
}

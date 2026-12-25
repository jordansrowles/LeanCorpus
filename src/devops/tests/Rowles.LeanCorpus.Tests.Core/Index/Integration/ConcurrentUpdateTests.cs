using System.Collections.Concurrent;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Several threads update and delete their own documents while others commit, merge, take snapshots and search. Each
/// thread knows what it wrote and when, so every view of the index can be checked: it must hold each document once, in
/// a version that was current while the view was made.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class ConcurrentUpdateTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Writers = 3;
    private const int KeysPerWriter = 10;
    private const int Gone = 0;

    [Theory(DisplayName = "Concurrent updates: Every view holds each document once, in a current version", Timeout = 120_000)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    public async Task EveryView_HoldsCurrentVersions(int seed)
    {
        string path = Path.Combine(fixture.Path, $"seed-{seed}");
        bool soft = seed % 4 == 3;
        var journal = new Journal();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(seed)))
        {
            await writer.CommitAsync(TestContext.Current.CancellationToken);
            using var stop = new CancellationTokenSource();
            Task[] writers = [.. Enumerable.Range(0, Writers).Select(thread => Task.Run(() => Write(writer, journal, soft, thread, seed)))];
            Task[] others =
            [
                Task.Run(() => Repeat(stop, () => journal.Check("commit", () =>
                {
                    writer.Commit();
                    using var latest = new MMapDirectory(path);
                    using var searcher = new IndexSearcher(latest);
                    return Versions(searcher);
                }))),
                Task.Run(() => Repeat(stop, () => journal.Check("snapshot", () =>
                {
                    var snapshot = writer.CreateSnapshot();
                    try
                    {
                        using var searcher = new IndexSearcher(directory, snapshot.Segments);
                        return Versions(searcher);
                    }
                    finally
                    {
                        writer.ReleaseSnapshot(snapshot);
                    }
                }))),
                Task.Run(() => Maintain(stop, writer, new Random(seed * 1_000))), // NOSONAR: S2245, repeatable test data, not security.
            ];

            // Any failure ends the test, so the others must not wait for each other for ever.
            await Task.WhenAny(Task.WhenAll(writers), Task.WhenAny(others));
            await stop.CancelAsync();
            await Task.WhenAll([.. writers, .. others]);

            journal.Check("last commit", () =>
            {
                writer.Commit();
                using var searcher = new IndexSearcher(directory);
                return Versions(searcher);
            });
        }

        using (var directory = new MMapDirectory(path))
        {
            Assert.Empty(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error));
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = soft }))
                writer.ForceMerge(1);
            journal.Check("merged after reopening", () =>
            {
                using var searcher = new IndexSearcher(directory);
                return Versions(searcher);
            });
        }
    }

    [Theory(DisplayName = "Concurrent updates: Closing the writer leaves the last commit, and nothing writes afterwards", Timeout = 120_000)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    public async Task ClosingTheWriter_LeavesTheLastCommit(int seed)
    {
        string path = Path.Combine(fixture.Path, $"closing-{seed}");
        for (int round = 0; round < 8; round++)
        {
            var journal = new Journal();
            using var directory = new MMapDirectory(path);
            var writer = new IndexWriter(directory, Config(seed));
            writer.DeleteDocuments(new MatchAllDocsQuery());
            await writer.CommitAsync(TestContext.Current.CancellationToken);
            long committed = journal.Now();
            using var stop = new CancellationTokenSource();
            Task[] running =
            [
                .. Enumerable.Range(0, Writers).Select(thread => Task.Run(() => UntilClosed(() => Write(writer, journal, seed % 4 == 3, thread, seed + round)))),
                Task.Run(() => UntilClosed(() => Repeat(stop, () => { long asked = journal.Now(); writer.Commit(); committed = asked; }))),
                Task.Run(() => UntilClosed(() => Repeat(stop, () => _ = writer.GetNrtSegments()))),
                Task.Run(() => UntilClosed(() => Repeat(stop, () => writer.ReleaseSnapshot(writer.CreateSnapshot())))),
                Task.Run(() => UntilClosed(() => Maintain(stop, writer, new Random(seed + round)))), // NOSONAR: S2245, repeatable test data, not security.
            ];
            await Task.Delay(10 + round * 15, TestContext.Current.CancellationToken);
            writer.Dispose();

            // Another writer may open the index at once, so the closed one must leave its files alone from here on.
            string[] files = Files(path);
            await stop.CancelAsync();
            await Task.WhenAll(running);
            Assert.Equal(files, Files(path));
            journal.Check($"round {round}, after closing", () =>
            {
                using var searcher = new IndexSearcher(directory);
                return Versions(searcher);
            }, committed);
        }
    }

    private static string[] Files(string path)
        => [.. new DirectoryInfo(path).GetFiles().Select(static file => $"{file.Name} {file.Length}").Order(StringComparer.Ordinal)];

    private static void UntilClosed(Action action)
    {
        try
        {
            action();
        }
        catch (ObjectDisposedException)
        {
            // The writer was closed, which is what the test is about.
        }
    }

    private static IndexWriterConfig Config(int seed) => new()
    {
        DurableCommits = false,
        SoftDeletesEnabled = seed % 4 == 3,
        SoftDeleteRetentionSeconds = 0.001,
        UseCompoundFile = seed % 2 == 0,
        MaxBufferedDocs = seed % 3 == 0 ? 3 : 40,
        IndexingConcurrency = 1 + seed % 4,
        MergePolicy = new TieredMergePolicy { SegmentsPerTier = 2, MaxMergeAtOnce = 3 },
    };

    #region Changes

    private static void Write(IndexWriter writer, Journal journal, bool soft, int thread, int seed)
    {
        var random = new Random(seed * 100 + thread); // NOSONAR: S2245, repeatable test data, not security.
        int version = 0;
        for (int step = 0; step < 120; step++)
        {
            string key = Key(random);
            int next = ++version;
            switch (random.Next(10))
            {
                case 0:
                    journal.Change([(key, Gone)], () => writer.DeleteDocuments(new TermQuery("id", key)));
                    break;
                case 1:
                    journal.Change([(key, Gone)], () => writer.DeleteDocuments(new PrefixQuery("id", key)));
                    break;
                case 2 when soft:
                    journal.Change([(key, Gone)], () => writer.SoftDeleteDocuments(new TermQuery("id", key)));
                    break;
                case 3:
                    journal.Change([(key, next)], () => writer.UpdateDocuments(new PrefixQuery("id", key), Book(key, next)));
                    break;
                case 4:
                    string[] keys = [.. Enumerable.Range(0, 4).Select(_ => Key(random)).Distinct()];
                    journal.Change([.. keys.Select(each => (each, next))], () => writer.UpdateDocuments("id", [.. keys.Select(each => (each, Book(each, next)))]));
                    break;
                default:
                    journal.Change([(key, next)], () => writer.UpdateDocument("id", key, Book(key, next)));
                    break;
            }
        }

        string Key(Random from) => $"{(char)('a' + thread)}{from.Next(KeysPerWriter)}";
    }

    private static void Maintain(CancellationTokenSource stop, IndexWriter writer, Random random)
    {
        Repeat(stop, () =>
        {
            switch (random.Next(5))
            {
                case 0: writer.ForceMerge(random.Next(1, 4)); break;
                case 1: writer.Compact(); break;
                case 2: writer.WaitForMerges(CancellationToken.None); break;
                case 3: _ = writer.GetNrtSegments(); break;
                default: writer.Commit(); break;
            }
        });
    }

    private static void Repeat(CancellationTokenSource stop, Action action)
    {
        while (!stop.IsCancellationRequested)
            action();
    }

    private static LeanDocument Book(string id, int version)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, stored: true));
        document.Add(new StringField("version", $"{version}", stored: true));
        document.Add(new TextField("body", $"shared text of {id} and version{version}"));
        document.Add(new Int64Field("number", version));
        return document;
    }

    #endregion

    #region Checking

    private static List<(string Key, int Version)> Versions(IndexSearcher searcher)
    {
        var hits = searcher.Search(new MatchAllDocsQuery(), 10_000).ScoreDocs;
        // A term must find the same documents as going through all of them.
        Assert.Equal(hits.Length, searcher.Count(new TermQuery("body", "shared")));
        return [.. hits.Select(hit =>
        {
            var stored = searcher.GetStoredFields(hit.DocId);
            return (stored["id"][0], int.Parse(stored["version"][0], System.Globalization.CultureInfo.InvariantCulture));
        })];
    }

    /// <summary>When each change began and ended, by a clock that only counts.</summary>
    private sealed class Journal
    {
        private readonly ConcurrentDictionary<string, List<(int Version, long Began, long Ended)>> _changes = new();
        private long _clock;

        internal long Now() => Interlocked.Increment(ref _clock);

        internal void Change((string Key, int Version)[] changes, Action change)
        {
            long began = Now();
            foreach (var (key, version) in changes)
            {
                var all = _changes.GetOrAdd(key, static _ => []);
                lock (all)
                    all.Add((version, began, long.MaxValue));
            }

            change();
            long ended = Now();
            foreach (var (key, _) in changes)
            {
                var all = _changes[key];
                lock (all)
                    all[^1] = all[^1] with { Ended = ended };
            }
        }

        /// <summary>Every document must be in a version that no change had replaced for good before the view was asked for.</summary>
        internal void Check(string name, Func<List<(string Key, int Version)>> view, long? since = null)
        {
            long asked = since ?? Now();
            var found = view().ToLookup(static document => document.Key, static document => document.Version);
            long seen = Now();
            foreach (var (key, all) in _changes)
            {
                (int Version, long Began, long Ended)[] changes;
                lock (all)
                    changes = [(Gone, 0, 0), .. all];
                int[] possible = [.. changes.Where((change, i) => change.Began < seen && (i == changes.Length - 1 || changes[i + 1].Ended > asked)).Select(static change => change.Version)];
                int[] versions = [.. found[key]];
                Assert.True(versions.Length <= 1 && possible.Contains(versions.Length == 0 ? Gone : versions[0]),
                    $"{name}: {key} was found as [{string.Join(' ', versions)}], but only {string.Join(' ', possible.Distinct())} were current (0 is deleted).");
            }

            Assert.DoesNotContain(found, group => !_changes.ContainsKey(group.Key));
        }
    }

    #endregion
}

using System.Globalization;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;

/// <summary>
/// Runs random steps on an index while its settings change every time it is opened, and compares each answer with the
/// documents it should hold. None of these settings may change an answer.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class RandomSettingsTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int StepsPerRun = 40;

    /// <summary>Each setting with the values to try. The first is the default.</summary>
    private static readonly (string Name, (string Value, Action<Settings> Apply)[] Values)[] Choices =
    [
        Choice("RamBufferSizeMB", [512, 0.01], static (s, v) => s.Writer.RamBufferSizeMB = v),
        Choice("MaxBufferedDocs", [10_000, 1, 2, 7], static (s, v) => s.Writer.MaxBufferedDocs = v),
        Choice("IndexingConcurrency", [0, 1, 3], static (s, v) => s.Writer.IndexingConcurrency = v),
        Choice("MaxConcurrentFlushes", [1, 3], static (s, v) => s.Writer.MaxConcurrentFlushes = v),
        Choice("MaxQueuedDocs", [20_000, 0, 4], static (s, v) => s.Writer.MaxQueuedDocs = v),
        Choice("MaxQueuedBytes", [512L << 20, 0, 1], static (s, v) => s.Writer.MaxQueuedBytes = v),
        Choice("StorePayloads", [false, true], static (s, v) => s.Writer.StorePayloads = v),
        Choice("StoreTermVectors", [false, true], static (s, v) => s.Writer.StoreTermVectors = v),
        Choice("UseCompoundFile", [false, true], static (s, v) => s.Writer.UseCompoundFile = v),
        Choice("DurableCommits", [true, false], static (s, v) => s.Writer.DurableCommits = v),
        Choice("CompressionPolicy", [FieldCompressionPolicy.Deflate, FieldCompressionPolicy.None, FieldCompressionPolicy.Brotli], static (s, v) => s.Writer.CompressionPolicy = v),
        Choice("StoredFieldBlockSize", [16, 1, 3], static (s, v) => s.Writer.StoredFieldBlockSize = v),
        Choice("MergePolicy", ["default", "none", "log", "tiered"], static (s, v) => s.Writer.MergePolicy = v switch
        {
            "none" => NoMergePolicy.Instance,
            "log" => new LogByteSizeMergePolicy(mergeThreshold: 2),
            "tiered" => new TieredMergePolicy(mergeThreshold: 2) { FloorSegmentMB = 0.001, DeletesPctAllowed = 1 },
            _ => s.Writer.MergePolicy
        }),
        Choice("BKDMaxLeafSize", [512, 2], static (s, v) => s.Writer.BKDMaxLeafSize = v),
        Choice("MergeThrottleSegments", [0, 1], static (s, v) => s.Writer.MergeThrottleSegments = v),
        Choice("MaxConcurrentMerges", [1, 3], static (s, v) => s.Writer.MaxConcurrentMerges = v),
        Choice("MaxPendingMergeBytes", [4L << 30, 0, 1], static (s, v) => s.Writer.MaxPendingMergeBytes = v),
        Choice("BuildHnswOnFlush", [false, true], static (s, v) => s.Writer.BuildHnswOnFlush = v),
        Choice("SoftDeletesEnabled", [false, true], static (s, v) => s.Writer.SoftDeletesEnabled = v),
        Choice("DeletionPolicy", ["latest", "last three"], static (s, v) => s.Writer.DeletionPolicy = v == "latest" ? new KeepLatestCommitPolicy() : new KeepLastNCommitsPolicy(3)),
        Choice("StoreTraceLevel", [StoreTraceLevel.Summary, StoreTraceLevel.Verbose], static (s, v) => s.Writer.StoreTraceLevel = v),
        Choice("IndexSort", ["none", "order", "names"], static (s, v) => s.Writer.IndexSort = v switch
        {
            "order" => new IndexSort(SortField.Numeric("order", descending: true)),
            "names" => new IndexSort(SortField.String("names"), SortField.Numeric("order")),
            _ => null
        }),
        Choice("FileCheckMode", [FileCheckMode.Background, FileCheckMode.OnOpen], static (s, v) => s.Searcher.FileCheckMode = v),
        Choice("ParallelSearch", [false, true], static (s, v) => s.Searcher.ParallelSearch = v),
        Choice("MaxConcurrency", [-1, 1, 3], static (s, v) => s.Searcher.MaxConcurrency = v),
        Choice("EnableQueryCache", [false, true], static (s, v) => s.Searcher.EnableQueryCache = v),
        Choice("QueryCacheMaxEntries", [1024, 1], static (s, v) => s.Searcher.QueryCacheMaxEntries = v),
        Choice("MaxCachedSegmentReaders", [256, 1], static (s, v) => s.Searcher.MaxCachedSegmentReaders = v),
        Choice("MaxCachedSegmentReaderBytes", [256L << 20, 1], static (s, v) => s.Searcher.MaxCachedSegmentReaderBytes = v),
        Choice("EnableBlockMaxWand", [false, true], static (s, v) => s.Searcher.EnableBlockMaxWand = v),
    ];

    private static readonly int[][] Rows = CoverEveryPair();

    /// <summary>Every row of the table, and more random ones when <c>CHAOS_ITERATIONS</c> asks for them.</summary>
    public static TheoryData<int> Runs => [.. Enumerable.Range(0, Math.Max(Rows.Length, ExtraRuns))];

    private static int ExtraRuns => Environment.GetEnvironmentVariable("CHAOS_ITERATIONS") is null ? 0 : ChaosConfig.FsCheckIterations;

    [Theory(DisplayName = "Random settings: No setting changes what an index holds or answers")]
    [MemberData(nameof(Runs))]
    public void Settings_NeverChangeTheAnswers(int run)
    {
        string path = Path.Combine(fixture.Path, $"settings-{run}");
        Directory.CreateDirectory(path);
        var random = new Random(run); // NOSONAR: S2245, a seeded generator makes a failure repeatable.
        var log = new List<string>();
        int row = run;
        Settings Next()
        {
            int[] chosen = row < Rows.Length ? Rows[row] : [.. Choices.Select(choice => random.Next(choice.Values.Length))];
            row = (row + 1) % Math.Max(Rows.Length, ExtraRuns);
            log.Add("open with " + Describe(chosen));
            return new Settings(chosen);
        }

        try
        {
            using var index = new CheckedIndex(path, Next(), random, log);
            for (int step = 0; step < StepsPerRun; step++)
            {
                if (random.Next(12) == 0)
                    index.Reopen(Next());
                else
                    index.TakeStep();
            }

            index.Finish();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Run {run} failed after: {string.Join("; ", log)}", exception);
        }
    }

    [Fact(DisplayName = "Random settings: The table holds every pair of values")]
    public void Table_HoldsEveryPair()
    {
        for (int a = 0; a < Choices.Length; a++)
        {
            for (int b = a + 1; b < Choices.Length; b++)
            {
                int pairs = Rows.Select(row => (row[a], row[b])).Distinct().Count();
                Assert.True(pairs == Choices[a].Values.Length * Choices[b].Values.Length, $"{Choices[a].Name} with {Choices[b].Name}: {pairs} pairs");
            }
        }

        Assert.InRange(Rows.Length, 12, 40);
    }

    #region Settings

    private static (string, (string, Action<Settings>)[]) Choice<T>(string name, T[] values, Action<Settings, T> apply)
        => (name, [.. values.Select(value => (Convert.ToString(value, CultureInfo.InvariantCulture)!, (Action<Settings>)(settings => apply(settings, value))))]);

    private static string Describe(int[] row)
    {
        string changed = string.Join(", ", row.Select(static (value, i) => (value, i)).Where(static item => item.value != 0)
            .Select(static item => $"{Choices[item.i].Name}={Choices[item.i].Values[item.value].Value}"));
        return changed.Length == 0 ? "the defaults" : changed;
    }

    /// <summary>Builds a table in which any two values of two settings meet in at least one row. The first row is the defaults.</summary>
    private static int[][] CoverEveryPair()
    {
        var open = new HashSet<(int A, int ValueA, int B, int ValueB)>();
        for (int a = 0; a < Choices.Length; a++)
            for (int b = a + 1; b < Choices.Length; b++)
                for (int x = 0; x < Choices[a].Values.Length; x++)
                    for (int y = 0; y < Choices[b].Values.Length; y++)
                        open.Add((a, x, b, y));

        var random = new Random(1); // NOSONAR: S2245, the table must be the same every time.
        var rows = new List<int[]>();
        for (int[] row = new int[Choices.Length]; ; row = Best())
        {
            rows.Add(row);
            for (int a = 0; a < row.Length; a++)
                for (int b = a + 1; b < row.Length; b++)
                    open.Remove((a, row[a], b, row[b]));
            if (open.Count == 0)
                return [.. rows];
        }

        int[] Best()
        {
            var first = open.Order().First();
            int[] best = [];
            int most = -1;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                int[] row = [.. Enumerable.Repeat(-1, Choices.Length)];
                (row[first.A], row[first.B]) = (first.ValueA, first.ValueB);
                int covered = 1;
                foreach (int setting in Enumerable.Range(0, row.Length).Where(i => row[i] < 0).OrderBy(_ => random.Next()).ToArray())
                {
                    int Gain(int value) => Enumerable.Range(0, row.Length).Count(other => row[other] >= 0 && open.Contains(
                        other < setting ? (other, row[other], setting, value) : (setting, value, other, row[other])));
                    int chosen = Enumerable.Range(0, Choices[setting].Values.Length).OrderByDescending(Gain).ThenBy(_ => random.Next()).First();
                    covered += Gain(chosen);
                    row[setting] = chosen;
                }

                if (covered > most)
                    (best, most) = (row, covered);
            }

            return best;
        }
    }

    private sealed class Settings
    {
        public Settings(int[]? row = null)
        {
            for (int i = 0; i < (row?.Length ?? 0); i++)
                Choices[i].Values[row![i]].Apply(this);
        }

        public IndexWriterConfig Writer { get; } = new() { Schema = FieldUsageSchemas.SortAndFacet };

        public IndexSearcherConfig Searcher { get; } = new();
    }

    #endregion

    #region Documents

    private static readonly string[] Words = ["stone", "river", "lamp", "stoneware", "cloud", "ember"];

    /// <summary>A document's contents follow from its number and version, so nothing else has to be remembered.</summary>
    private sealed record Item(int Id, int Version, int? Block = null)
    {
        private Random Random => new(Id * 1000 + Version); // NOSONAR: S2245, repeatable contents.

        public string Kind => $"kind{Id % 4}";
        public string[] Body { get { var random = Random; return [.. Enumerable.Range(0, 1 + random.Next(12)).Select(_ => Words[random.Next(Words.Length)])]; } }
        public double[] Prices => [.. Enumerable.Range(0, (Id + Version) % 4).Select(i => (Id * 7 + Version * 13 + i * 31) % 50 / 2.0)];
        public long[] Ticks => [.. Enumerable.Range(0, (Id + Version) % 3).Select(i => (1L << 60) + (Id * 5 + Version * 3 + i * 17) % 40)];
        public string[] Names => [.. Enumerable.Range(0, (Id * 3 + Version) % 3).Select(i => Words[(Id + Version + i * 2) % Words.Length])];
        public float[] Vector { get { var random = Random; return [.. Enumerable.Range(0, 6).Select(_ => random.NextSingle() - 0.5f)]; } }

        public LeanDocument Create()
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"{Id}"));
            document.Add(new StringField("version", $"{Version}"));
            document.Add(new StringField("kind", Kind));
            document.Add(new StringField("block", $"{Block}"));
            document.Add(new TextField("body", string.Join(' ', Body)));
            document.Add(new NumericField("order", Id));
            foreach (double price in Prices)
                document.Add(new NumericField("price", price));
            foreach (long tick in Ticks)
                document.Add(new Int64Field("tick", tick));
            foreach (string name in Names)
                document.Add(new StringField("names", name));
            document.Add(new VectorField("vector", Vector));
            document.Add(new BinaryField("raw", new[] { (byte)Id, (byte)Version }));
            return document;
        }
    }

    private static readonly (string Name, Query Query, Func<Item, bool> Matches)[] Queries =
    [
        ("everything", new MatchAllDocsQuery(), static _ => true),
        ("a kind", new TermQuery("kind", "kind1"), static item => item.Kind == "kind1"),
        ("a word", new TermQuery("body", "stone"), static item => item.Body.Contains("stone")),
        ("a phrase", new PhraseQuery("body", "stone", "river"), static item => item.Body.Zip(item.Body.Skip(1)).Contains(("stone", "river"))),
        ("a prefix", new PrefixQuery("body", "ston"), static item => item.Body.Any(static word => word.StartsWith("ston", StringComparison.Ordinal))),
        ("prices", new RangeQuery("price", 5, 12), static item => item.Prices.Any(static price => price is >= 5 and <= 12)),
        ("ticks", new Int64RangeQuery("tick", (1L << 60) + 10, (1L << 60) + 20), static item => item.Ticks.Any(static tick => tick - (1L << 60) is >= 10 and <= 20)),
        ("either word", new BooleanQuery.Builder().Add(new TermQuery("body", "lamp"), Occur.Should).Add(new TermQuery("body", "cloud"), Occur.Should).Build(),
            static item => item.Body.Contains("lamp") || item.Body.Contains("cloud")),
        ("both words, not a kind", new BooleanQuery.Builder().Add(new TermQuery("body", "lamp"), Occur.Must).Add(new TermQuery("body", "cloud"), Occur.Must).Add(new TermQuery("kind", "kind2"), Occur.MustNot).Build(),
            static item => item.Body.Contains("lamp") && item.Body.Contains("cloud") && item.Kind != "kind2"),
    ];

    #endregion

    /// <summary>An index beside the documents it should hold.</summary>
    private sealed class CheckedIndex : IDisposable
    {
        private static CancellationToken Stop => TestContext.Current.CancellationToken;

        private readonly string _path;
        private readonly Random _random;
        private readonly List<string> _log;
        private readonly MMapDirectory _directory;
        private Dictionary<int, Item> _working = [];
        private Dictionary<int, Item> _committed = [];
        private Dictionary<int, Item>? _prepared;
        private readonly List<Action<Dictionary<int, Item>>> _sincePrepared = [];
        private Settings _settings;
        private IndexWriter _writer;
        private int _nextId;
        private int _nextVersion = 1;
        private bool _softDeleted;

        public CheckedIndex(string path, Settings settings, Random random, List<string> log)
        {
            (_path, _settings, _random, _log) = (path, settings, random, log);
            _directory = new MMapDirectory(path);
            _writer = new IndexWriter(_directory, settings.Writer);
        }

        public void TakeStep()
        {
            switch (_random.Next(16))
            {
                case 0 or 1 or 2:
                    Item added = New();
                    Log($"add {added.Id}", () => _writer.AddDocument(added.Create()));
                    Change(items => items[added.Id] = added);
                    break;
                case 3 or 4:
                    Item[] several = [.. Enumerable.Range(0, 2 + _random.Next(8)).Select(_ => New())];
                    LeanDocument[] documents = [.. several.Select(static item => item.Create())];
                    Log($"add {several[0].Id} to {several[^1].Id}", () =>
                    {
                        if (several[0].Id % 2 == 0)
                            _writer.AddDocuments(documents);
                        else
                            _writer.AddDocumentsConcurrent(documents);
                    });
                    Change(items => Array.ForEach(several, item => items[item.Id] = item));
                    break;
                case 5 when _settings.Writer.IndexSort is null:
                    int block = _nextId;
                    Item[] members = [.. Enumerable.Range(0, 2 + _random.Next(3)).Select(_ => New() with { Block = block })];
                    Log($"add block {block}", () => _writer.AddDocumentBlock([.. members.Select(static item => item.Create())]));
                    Change(items => Array.ForEach(members, item => items[item.Id] = item));
                    break;
                case 6 or 7 when Pick() is { } old:
                    Item replacement = old with { Version = _nextVersion++ };
                    Log($"update {old.Id}", () => _writer.UpdateDocument("id", $"{old.Id}", replacement.Create()));
                    Change(items => items[old.Id] = replacement);
                    break;
                case 8 when Pick() is { } removed:
                    var one = new TermQuery("id", $"{removed.Id}");
                    Log($"delete {removed.Id}", () => Delete(one));
                    Change(items => items.Remove(removed.Id));
                    break;
                case 9 when _working.Values.FirstOrDefault(static item => item.Block is not null)?.Block is { } whole:
                    Log($"delete block {whole}", () => Delete(new TermQuery("block", $"{whole}")));
                    Change(items => Remove(items, item => item.Block == whole));
                    break;
                case 10 when _prepared is null:
                    Log("prepare", _writer.PrepareCommit);
                    _prepared = new(_working);
                    _sincePrepared.Clear();
                    break;
                case 11 when _prepared is not null:
                    Log("roll back", _writer.Rollback);
                    _working = new(_committed);
                    _sincePrepared.ForEach(change => change(_working));
                    _prepared = null;
                    Check();
                    break;
                case 12 when _prepared is null:
                    Publish("force merge", () => _writer.ForceMerge(1 + _random.Next(2)));
                    break;
                case 13 when _prepared is null:
                    Publish("compact", () => _writer.Compact());
                    break;
                default:
                    Commit();
                    Check();
                    break;
            }
        }

        public void Reopen(Settings settings)
        {
            // Closing the writer abandons what was not committed.
            _writer.Dispose();
            (_working, _prepared, _settings) = (new(_committed), null, settings);
            _writer = new IndexWriter(_directory, settings.Writer);
            Check();
        }

        /// <summary>Merges everything into one segment and compares it with a new index of the same documents.</summary>
        public void Finish()
        {
            Commit();
            Publish("force merge", () => _writer.ForceMerge(1));
            Check();
            var report = IndexValidator.Check(_directory, new IndexCheckOptions { Deep = true });
            Assert.Empty(report.DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error).Select(static issue => $"{issue.Code} {issue.FileName}: {issue.Message}"));

            // Documents that are only marked as deleted still count towards the scores until their retention ends.
            if (_softDeleted)
                return;

            string plainPath = _path + "-plain";
            Directory.CreateDirectory(plainPath);
            using var plainDirectory = new MMapDirectory(plainPath);
            using (var plain = new IndexWriter(plainDirectory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, DurableCommits = false }))
            {
                plain.AddDocuments([.. _committed.Values.OrderBy(static item => item.Id).Select(static item => item.Create())]);
                plain.Commit();
            }

            using var expected = new IndexSearcher(plainDirectory);
            using var actual = new IndexSearcher(_directory, _settings.Searcher);
            foreach (var (name, query, _) in Queries)
            {
                var wanted = Scores(expected, query);
                var found = Scores(actual, query);
                Assert.All(wanted, item => Assert.Equal((name, item.Key, item.Value), (name, item.Key, MathF.Abs(found[item.Key] - item.Value) < 1e-5f ? item.Value : found[item.Key])));
            }
        }

        public void Dispose()
        {
            _writer.Dispose();
            _directory.Dispose();
        }

        private void Commit() => Publish("commit", _writer.Commit);

        /// <summary>Runs a step that ends with a commit. After a prepared commit it publishes only what was prepared.</summary>
        private void Publish(string step, Action action)
        {
            Log(step, action);
            (_committed, _prepared) = (new(_prepared ?? _working), null);
        }

        private void Check()
        {
            using var searcher = new IndexSearcher(_directory, _settings.Searcher);
            Item[] items = [.. _committed.Values.OrderBy(static item => item.Id)];
            foreach (var (name, query, matches) in Queries)
            {
                TopDocs results = searcher.Search(query, 10_000, Stop);
                string[] wanted = [.. items.Where(matches).Select(static item => $"{item.Id}.{item.Version}").Order(StringComparer.Ordinal)];
                Assert.Equal((name, string.Join(' ', wanted)), (name, string.Join(' ', results.ScoreDocs.Select(hit => Name(searcher, hit)).Order(StringComparer.Ordinal))));
                Assert.Equal((name, wanted.Length), (name, results.TotalHits));
                Assert.Equal((name, results.ScoreDocs.Take(3).Select(static hit => hit.Score)), (name, searcher.Search(query, 3, Stop).ScoreDocs.Select(static hit => hit.Score)), Top.Same);
            }

            Assert.Equal(items.Reverse().Take(10).Select(static item => $"{item.Id}.{item.Version}"),
                searcher.Search(new MatchAllDocsQuery(), 10, SortField.Numeric("order", descending: true)).ScoreDocs.Select(hit => Name(searcher, hit)));
            Assert.Equal(items.OrderBy(LowestName, StringComparer.Ordinal).ThenBy(static item => item.Id).Take(10).Select(static item => $"{item.Id}.{item.Version}"),
                searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("names"), SortField.Numeric("order")).ScoreDocs.Select(hit => Name(searcher, hit)));

            // A search for one word sorted by one field stops early in segments that say they are in that order.
            var word = new TermQuery("kind", "kind1");
            Item[] ofKind = [.. items.Where(static item => item.Kind == "kind1")];
            Assert.Equal(ofKind.Reverse().Take(3).Select(static item => $"{item.Id}.{item.Version}"),
                searcher.Search(word, 3, SortField.Numeric("order", descending: true)).ScoreDocs.Select(hit => Name(searcher, hit)));
            Assert.Equal(ofKind.Select(LowestName).Order(StringComparer.Ordinal).Take(3),
                searcher.Search(word, 3, SortField.String("names")).ScoreDocs.Select(hit => LowestName(_committed[int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture)])));

            var buckets = searcher.SearchWithFacets(new MatchAllDocsQuery(), 1, "kind").Facets;
            Assert.Equal(items.CountBy(static item => item.Kind).OrderBy(static pair => pair.Key).Select(static pair => $"{pair.Key}={pair.Value}"),
                buckets.SelectMany(static facet => facet.Buckets).Select(static bucket => $"{bucket.Value}={bucket.Count}").Order(StringComparer.Ordinal));

            foreach (var block in items.Where(static item => item.Block is not null).GroupBy(static item => item.Block))
            {
                var parents = searcher.Search(new BlockJoinQuery(new TermQuery("id", $"{block.First().Id}")), 10, Stop).ScoreDocs;
                Assert.Equal((block.Key, $"{block.Last().Id}.{block.Last().Version}"), (block.Key, string.Join(' ', parents.Select(hit => Name(searcher, hit)))));
            }

            foreach (Item item in items.Where(item => item.Id % 5 == _nextId % 5))
            {
                ScoreDoc hit = Assert.Single(searcher.Search(new TermQuery("id", $"{item.Id}"), 10, Stop).ScoreDocs);
                var stored = searcher.GetStoredFields(hit.DocId);
                Assert.Equal(string.Join(' ', item.Body), Assert.Single(stored["body"]));
                Assert.Equal(item.Names, stored.TryGetValue("names", out var names) ? names : []);
                ScoreDoc nearest = searcher.Search(new VectorQuery("vector", item.Vector, topK: 3, efSearch: 400), 1, Stop).ScoreDocs[0];
                Assert.Equal($"{item.Id}.{item.Version}", Name(searcher, nearest));
            }
        }

        private void Change(Action<Dictionary<int, Item>> change)
        {
            change(_working);
            if (_prepared is not null)
                _sincePrepared.Add(change);
        }

        private void Delete(TermQuery query)
        {
            if (_settings.Writer.SoftDeletesEnabled)
            {
                _writer.SoftDeleteDocuments(query);
                _softDeleted = true;
            }
            else
                _writer.DeleteDocuments(query);
        }

        private void Log(string step, Action action)
        {
            _log.Add(step);
            action();
        }

        private static string LowestName(Item item) => item.Names.DefaultIfEmpty("").Min(StringComparer.Ordinal)!;

        private Item New() => new(_nextId++, 0);

        /// <summary>A document outside a block. Members of a block are only ever removed together.</summary>
        private Item? Pick()
        {
            Item[] alone = [.. _working.Values.Where(static item => item.Block is null).OrderBy(static item => item.Id)];
            return alone.Length == 0 ? null : alone[_random.Next(alone.Length)];
        }

        private static void Remove(Dictionary<int, Item> items, Func<Item, bool> which)
        {
            foreach (int id in items.Values.Where(which).Select(static item => item.Id).ToArray())
                items.Remove(id);
        }

        private static string Name(IndexSearcher searcher, ScoreDoc hit)
        {
            var stored = searcher.GetStoredFields(hit.DocId);
            return $"{stored["id"][0]}.{stored["version"][0]}";
        }

        private static Dictionary<string, float> Scores(IndexSearcher searcher, Query query)
            => searcher.Search(query, 10_000, Stop).ScoreDocs.ToDictionary(hit => Name(searcher, hit), static hit => hit.Score);
    }

    private sealed class Top : IEqualityComparer<(string, IEnumerable<float>)>
    {
        public static readonly Top Same = new();

        public bool Equals((string, IEnumerable<float>) x, (string, IEnumerable<float>) y)
            => x.Item1 == y.Item1 && x.Item2.SequenceEqual(y.Item2);

        public int GetHashCode((string, IEnumerable<float>) value) => value.Item1.GetHashCode(StringComparison.Ordinal);
    }
}

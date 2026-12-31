using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>An index that is updated and searched all day must not gather files, segments or open handles.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class SteadyUseTests : IDisposable
{
    private const int Documents = 400;
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "steady-");
    public SteadyUseTests() => Directory.CreateDirectory(_path);
    public void Dispose() => Directory.Delete(_path, true);

    [Theory(DisplayName = "Steady use: Files, segments and open handles stay level while an index is updated and searched")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void UpdatingAndSearching_KeepsNothingBehind(bool compoundFiles, bool smallReaderCache)
    {
        const int rounds = 160;
        string backups = Path.Combine(_path, "backups");
        string index = Path.Combine(_path, "index");
        Directory.CreateDirectory(backups);
        Directory.CreateDirectory(index);
        var random = new Random(47); // NOSONAR: S2245, repeatable test data.
        var levels = new List<(int Segments, int Files, long Bytes, int Handles)>();

        using (var directory = new MMapDirectory(index))
        {
            using var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = compoundFiles, DurableCommits = false, Schema = FieldUsageSchemas.SortAndFacet });
            for (int id = 0; id < Documents; id++)
                writer.AddDocument(Item(id, random.Next(1_000)));
            writer.Commit();
            var searching = new IndexSearcherConfig();
            if (smallReaderCache) searching.MaxCachedSegmentReaders = 1;
            using var manager = new SearcherManager(directory, new SearcherManagerConfig { RefreshInterval = TimeSpan.FromHours(1), SearcherConfig = searching });

            for (int round = 0; round < rounds; round++)
            {
                for (int i = 0; i < 20; i++)
                {
                    int id = random.Next(Documents);
                    writer.UpdateDocument("id", $"{id}", Item(id, random.Next(1_000)));
                }
                writer.Commit();

                // A search that started before the refresh keeps its files until it ends.
                using (var before = manager.AcquireLease())
                {
                    manager.MaybeRefresh();
                    Assert.Equal(Documents, Search(before.Searcher));
                }
                Assert.Equal(Documents, manager.UsingSearcher(Search));

                if (round % 40 == 19)
                {
                    // A merge that ended since the commit is not part of it, and a backup needs an exact commit.
                    writer.WaitForMerges();
                    writer.Commit();
                    var snapshot = writer.CreateSnapshot();
                    string backup = Path.Combine(backups, $"{round}");
                    writer.BackupSnapshot(snapshot, backup);
                    writer.ReleaseSnapshot(snapshot);
                    Directory.Delete(backup, true);
                }
                if (round % 40 == 39) writer.ForceMerge(1);
                writer.WaitForMerges();
                writer.Commit();
                manager.MaybeRefresh();

                Assert.Empty(OpenFiles().Where(static file => file.EndsWith("(deleted)", StringComparison.Ordinal)));
                var current = writer.CommittedSegments.Select(static segment => segment.SegmentId).ToHashSet(StringComparer.Ordinal);
                string[] files = Directory.GetFiles(index);
                Assert.Empty(files.Select(Path.GetFileName).Where(name => name!.StartsWith("seg_", StringComparison.Ordinal)
                    && !current.Any(segment => name.StartsWith(segment + ".", StringComparison.Ordinal) || name.StartsWith(segment + "_", StringComparison.Ordinal))));
                levels.Add((current.Count, files.Length, files.Sum(static file => new FileInfo(file).Length), OpenFiles().Length));
            }
        }

        Assert.Empty(OpenFiles());
        Assert.True(!OperatingSystem.IsLinux() || levels.TrueForAll(static level => level.Handles > 0), "The open files were not found.");
        var early = levels[..80];
        var late = levels[80..];
        string report = string.Join(' ', levels.Where(static (_, i) => i % 10 == 9));
        Assert.True(late.Max(static level => level.Segments) <= early.Max(static level => level.Segments) + 2, report);
        Assert.True(late.Max(static level => level.Files) <= early.Max(static level => level.Files) * 1.3, report);
        Assert.True(late.Max(static level => level.Bytes) <= early.Max(static level => level.Bytes) * 1.3, report);
        Assert.True(late.Max(static level => level.Handles) <= early.Max(static level => level.Handles) * 1.3, report);
    }

    private static int Search(IndexSearcher searcher)
    {
        Assert.Equal(1, searcher.Search(new TermQuery("id", "7"), 10).TotalHits);
        Assert.Equal(Documents, searcher.Search(new RangeQuery("number", 0, 1_000), 10, SortField.Numeric("number")).TotalHits);
        Assert.Equal(Documents, searcher.Search(new PhraseQuery("body", "steady", "use"), 10).TotalHits);
        return searcher.Search(new TermQuery("body", "steady"), 10).TotalHits;
    }

    private static LeanDocument Item(int id, int number)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{id}"));
        document.Add(new NumericField("number", number));
        document.Add(new TextField("body", $"steady use number {number}"));
        return document;
    }

    /// <summary>The files of this test that the process has open or mapped. Linux only, so empty elsewhere.</summary>
    private string[] OpenFiles()
    {
        if (!OperatingSystem.IsLinux()) return [];
        var open = new List<string>();
        foreach (string handle in Directory.GetFiles("/proc/self/fd"))
        {
            try
            {
                if (new FileInfo(handle).LinkTarget is { } target && target.Contains(_path, StringComparison.Ordinal)) open.Add(target);
            }
            catch (IOException)
            {
                // Another test closed this one since the folder was read.
            }
        }
        open.AddRange(File.ReadAllLines("/proc/self/maps").Where(line => line.Contains(_path, StringComparison.Ordinal)));
        return [.. open];
    }
}

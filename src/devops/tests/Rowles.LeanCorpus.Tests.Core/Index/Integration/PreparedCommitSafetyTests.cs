using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A commit is only published when every file it names is there, and nothing removes those files between
/// <see cref="IndexWriter.PrepareCommit"/> and <see cref="IndexWriter.Commit"/>.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class PreparedCommitSafetyTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();
    private int _indexes;

    public void Dispose() => _fixture.Dispose();

    #region Files of a prepared commit

    [Theory(DisplayName = "Prepared commits: Releasing a snapshot keeps the deletions that the prepared commit names")]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleasingASnapshot_KeepsThePreparedDeletions(bool compound)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = compound }))
        {
            foreach (string id in new[] { "a", "b", "c" })
                writer.AddDocument(Book(id));
            writer.Commit();

            var snapshot = writer.CreateSnapshot();
            writer.DeleteDocuments(new TermQuery("id", "a"));
            writer.PrepareCommit();
            writer.DeleteDocuments(new TermQuery("id", "b"));
            _ = writer.GetNrtSegments();
            writer.ReleaseSnapshot(snapshot);
            writer.Commit();
            Assert.Equal("b c", Visible(path));

            writer.Commit();
            Assert.Equal("c", Visible(path));
        }

        Assert.Equal("c", Visible(path));
    }

    [Fact(DisplayName = "Prepared commits: Whatever happens after preparing, the published commit holds what was prepared")]
    public void AnythingAfterPreparing_LeavesThePreparedCommitWhole()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed); // NOSONAR: S2245, repeatable test data, not security.
            string path = NewPath();
            using var directory = new MMapDirectory(path);
            using var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = seed % 4 == 0, UseCompoundFile = seed % 2 == 0, MaxBufferedDocs = 4 });
            var live = new SortedSet<int>();
            var snapshots = new List<IndexSnapshot>();
            string published = "", log = $"seed {seed}:";
            string? prepared = null;
            int next = 0;

            for (int step = 0; step < 40; step++)
            {
                int choice = random.Next(12);
                log += $" {choice}";
                switch (choice)
                {
                    case < 3:
                        live.Add(next);
                        writer.AddDocument(Book($"{next++:D3}"));
                        break;
                    case < 6 when live.Count > 0:
                        int gone = live.ElementAt(random.Next(live.Count));
                        live.Remove(gone);
                        writer.DeleteDocuments(new TermQuery("id", $"{gone:D3}"));
                        break;
                    case 6 or 7:
                        _ = writer.GetNrtSegments();
                        break;
                    case 8:
                        snapshots.Add(writer.CreateSnapshot());
                        break;
                    case 9 when snapshots.Count > 0:
                        int held = random.Next(snapshots.Count);
                        writer.ReleaseSnapshot(snapshots[held]);
                        snapshots.RemoveAt(held);
                        break;
                    case 10:
                        writer.PrepareCommit();
                        prepared = Names(live);
                        break;
                    case 11:
                        writer.Commit();
                        published = prepared ?? Names(live);
                        prepared = null;
                        break;
                }

                Assert.True(published == Visible(path), $"{log}: expected {published}, found {Visible(path)}");
            }
        }

        static string Names(IEnumerable<int> live) => string.Join(' ', live.Select(id => $"{id:D3}"));
    }

    [Theory(DisplayName = "Prepared commits: Preparing fails when the published commit cannot be read, and rolls back nothing else")]
    [InlineData(StorageEffect.Fail, true)]
    [InlineData(StorageEffect.Fail, false)]
    [InlineData(StorageEffect.Deny, true)]
    [InlineData(StorageEffect.Deny, false)]
    internal void UnreadablePublishedCommit_StopsPreparing(StorageEffect effect, bool commitAfterwards)
    {
        using var chaos = new ChaosDirectoryFixture();
        string path = Directory.CreateDirectory(Path.Combine(chaos.Path, "index")).FullName;
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DeletionPolicy = new KeepLastNCommitsPolicy(2), MergePolicy = NoMergePolicy.Instance }))
        {
            foreach (string id in new[] { "a", "b" })
            {
                writer.AddDocument(Book(id));
                writer.Commit();
            }
            writer.AddDocument(Book("c"));

            using (new StorageFaultPlan(path, new StorageRule(FileOperation.Open, effect, "segments_2")))
                Assert.Contains("segments_2", Assert.Throws<IOException>(writer.PrepareCommit).Message, StringComparison.Ordinal);
            writer.Rollback();
            Assert.Equal("a b", Visible(path));
            if (commitAfterwards)
                writer.Commit();
        }

        Assert.Equal(commitAfterwards ? "a b c" : "a b", Visible(path));
    }

    [Theory(DisplayName = "Prepared commits: Rolling back keeps the files of a held snapshot until it is released")]
    [InlineData(false)]
    [InlineData(true)]
    public void RollingBack_KeepsTheFilesOfASnapshot(bool compound)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = compound, MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Book("a"));
        writer.Commit();
        writer.AddDocument(Book("b"));
        writer.PrepareCommit();

        var snapshot = writer.CreateSnapshot();
        string[] files = Directory.GetFiles(path, "seg_1*");
        Assert.NotEmpty(files);
        writer.Rollback();
        Assert.All(files, static file => Assert.True(File.Exists(file), file));
        writer.Commit();
        Assert.All(files, static file => Assert.True(File.Exists(file), file));

        writer.ReleaseSnapshot(snapshot);
        writer.Commit();
        Assert.Empty(Directory.GetFiles(path, "seg_1*"));
        Assert.Equal("a", Visible(path));
    }

    [Fact(DisplayName = "Prepared commits: A rollback that cannot remove files is still complete")]
    public void RollingBack_SurvivesAFailedCleanup()
    {
        using var chaos = new ChaosDirectoryFixture();
        string path = Directory.CreateDirectory(Path.Combine(chaos.Path, "index")).FullName;
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        writer.AddDocument(Book("a"));
        writer.Commit();
        writer.AddDocument(Book("b"));
        writer.PrepareCommit();
        writer.AddDocument(Book("c"));

        using (var plan = new StorageFaultPlan(path, new StorageRule(FileOperation.Open, StorageEffect.Fail, "segments_1")))
        {
            writer.Rollback();
            Assert.True(plan.HitCount(0) > 0);
        }
        Assert.NotEmpty(Directory.GetFiles(path, "seg_1*"));
        writer.Commit();
        Assert.Equal("a c", Visible(path));
        Assert.Empty(Directory.GetFiles(path, "seg_1*"));
    }

    #endregion

    #region Recovery beside a writer

    [Theory(DisplayName = "Recovery: Cleaning up beside an open writer removes none of its files")]
    [InlineData("flushed")]
    [InlineData("prepared")]
    [InlineData("publishing")]
    public void RecoveryBesideAWriter_ChangesNothing(string stage)
    {
        string path = NewPath();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Book("a"));
            writer.Commit();
            writer.AddDocument(Book("b"));
            using var hooks = new WriterTestHooks(writer);
            bool recovered = false;
            switch (stage)
            {
                case "flushed": _ = writer.GetNrtSegments(); Recover(); break;
                case "prepared": writer.PrepareCommit(); Recover(); break;
                default: hooks.CommitBeforePublication = _ => Recover(); break;
            }

            writer.Commit();
            Assert.True(recovered);
            Assert.Equal("a b", Visible(path));

            void Recover()
            {
                string[] before = [.. Directory.GetFiles(path).Order(StringComparer.Ordinal)];
                Assert.Equal(1, IndexRecovery.RecoverLatestCommit(path)!.Generation);
                Assert.Equal(before, Directory.GetFiles(path).Order(StringComparer.Ordinal));
                recovered = true;
            }
        }

        // With no writer it does clean up, and leaves no lock behind.
        string orphan = Path.Combine(path, "seg_9.seg"), staleLock = Path.Combine(path, "write.lock");
        File.WriteAllText(orphan, "{}");
        File.WriteAllText(staleLock, "stale");
        Assert.Equal(2, IndexRecovery.RecoverLatestCommit(path)!.Generation);
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(staleLock));
        Assert.Equal("a b", Visible(path));
    }

    #endregion

    #region Missing files

    [Fact(DisplayName = "Recovery: A commit whose segment has lost any of its files is not used")]
    public void MissingFiles_StopRecovery()
    {
        string source = NewPath();
        using (var directory = new MMapDirectory(source))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            UseCompoundFile = false, MergePolicy = NoMergePolicy.Instance, DeletionPolicy = new KeepLastNCommitsPolicy(2),
            Schema = FieldUsageSchemas.SortAndFacet
        }))
        {
            writer.AddDocument(Book("first"));
            writer.Commit();
            var document = Book("second");
            document.Add(new NumericField("price", 3.5));
            document.Add(new Int64Field("pages", 320));
            document.Add(new StringField("shelf", "history", stored: false));
            document.Add(new BinaryField("cover", new byte[] { 1, 2 }));
            writer.AddDocument(document);
            writer.Commit();
        }

        string[] recorded = [.. SegmentInfo.ReadFrom(Path.Combine(source, "seg_1.seg")).FormatVersions!.Keys];
        Assert.Contains(recorded, static suffix => suffix.StartsWith(".dv", StringComparison.Ordinal));
        foreach (string suffix in recorded)
        {
            string path = NewPath();
            Directory.CreateDirectory(path);
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(path, Path.GetFileName(file)));
            File.Delete(Path.Combine(path, "seg_1" + suffix));

            // Searches use the other files in place of a number tree that is missing or damaged.
            int expected = suffix is ".bkd" or ".bkdl" ? 2 : 1;
            Assert.True(expected == IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.Generation, suffix);
        }
    }

    [Theory(DisplayName = "Commits: A commit is refused when one of its files has gone, and the last one stays")]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void MissingFiles_StopTheCommit(bool durable, bool compound, bool prepare)
    {
        // The files are the same every time, so the first index only tells which there are.
        string[] files = Run(null, late: false);
        Assert.Contains("seg_1.seg", files);
        Assert.Contains(compound ? "seg_1.cfs" : "seg_1.pos", files);
        foreach (string file in files.Where(file => !file.EndsWith(".stats.json", StringComparison.Ordinal)))
        {
            Run(file, late: false);
            if (durable)
                Run(file, late: true);
        }

        string[] Run(string? missing, bool late)
        {
            string path = NewPath();
            string[] files;
            using (var directory = new MMapDirectory(path))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = durable, UseCompoundFile = compound, MergePolicy = NoMergePolicy.Instance }))
            {
                writer.AddDocument(Book("kept"));
                writer.Commit();
                writer.AddDocument(Book("new"));
                writer.AddDocument(Book("gone"));
                _ = writer.GetNrtSegments();
                writer.DeleteDocuments(new TermQuery("id", "gone"));
                _ = writer.GetNrtSegments();
                files = [.. Directory.GetFiles(path, "seg_1*").Select(file => Path.GetFileName(file))];
                if (missing is null)
                {
                    Assert.Contains(files, file => file.EndsWith(".del", StringComparison.Ordinal));
                    writer.Commit();
                    Assert.Equal("kept new", Visible(path));
                    return files;
                }

                using var hooks = new WriterTestHooks(writer);
                if (late)
                    hooks.CommitBeforePublication = _ => File.Delete(Path.Combine(path, missing));
                else
                    File.Delete(Path.Combine(path, missing));

                // Trying again must not get past the check either.
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var refusal = Record.Exception(prepare ? () => writer.PrepareCommit() : writer.Commit);
                    Assert.True(refusal is FileNotFoundException or InvalidDataException, $"{missing}, late {late}, attempt {attempt}: {refusal}");
                    Assert.Equal("kept", Visible(path));
                    Assert.Empty(Directory.GetFiles(path, "*.pending"));
                }
            }

            Assert.Equal("kept", Visible(path));
            using (var directory = new MMapDirectory(path))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = durable }))
            {
                writer.AddDocument(Book("later"));
                writer.Commit();
            }

            Assert.Equal("kept later", Visible(path));
            return files;
        }
    }

    [Theory(DisplayName = "Prepared commits: A file that goes after preparing stops the publication, and the last commit stays")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MissingFiles_StopThePublicationOfAPreparedCommit(bool durable, bool compound)
    {
        string[] files = Run(null);
        Assert.Contains(compound ? "seg_1.cfs" : "seg_1.pos", files);
        Assert.Contains(files, static file => file.EndsWith(".del", StringComparison.Ordinal));
        foreach (string file in files.Where(static file => !file.EndsWith(".stats.json", StringComparison.Ordinal)))
            Run(file);

        string[] Run(string? missing)
        {
            string path = NewPath();
            string[] files;
            using (var directory = new MMapDirectory(path))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = durable, UseCompoundFile = compound, MergePolicy = NoMergePolicy.Instance }))
            {
                writer.AddDocument(Book("kept"));
                writer.Commit();
                foreach (string id in new[] { "new", "gone", "later" })
                    writer.AddDocument(Book(id));
                _ = writer.GetNrtSegments();
                writer.DeleteDocuments(new TermQuery("id", "gone"));
                writer.PrepareCommit();
                files = [.. Directory.GetFiles(path, "seg_1*").Select(static file => Path.GetFileName(file))];

                // The writer moves on to a newer deletion file, but the prepared commit needs its own.
                writer.DeleteDocuments(new TermQuery("id", "later"));
                _ = writer.GetNrtSegments();
                if (missing is null)
                {
                    writer.Commit();
                    Assert.Equal("kept later new", Visible(path));
                    return files;
                }

                File.Delete(Path.Combine(path, missing));
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Assert.Contains(missing, Assert.Throws<FileNotFoundException>(writer.Commit).Message, StringComparison.Ordinal);
                    Assert.Equal("kept", Visible(path));
                }

                writer.Rollback();
                writer.AddDocument(Book("after"));
                writer.Commit();
            }

            Assert.Equal("after kept", Visible(path));
            return files;
        }
    }

    #endregion

    #region Helpers

    private string NewPath() => Path.Combine(_fixture.Path, $"index-{_indexes++}");

    private static LeanDocument Book(string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("text", "some words to find"));
        document.Add(new NumericField("price", id.Length));
        document.Add(new Int64Field("stock", id.Length));
        document.Add(new VectorField("vector", new float[] { 1, id.Length }));
        return document;
    }

    private static string Visible(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return string.Join(' ', searcher.Search(new MatchAllDocsQuery(), 1_000, TestContext.Current.CancellationToken).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).Order(StringComparer.Ordinal));
    }

    #endregion
}

using Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;
using Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;
using System.Collections.Concurrent;
using System.Diagnostics;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>Searchers check large files after opening, once each, and report what they find (ADR066).</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class BackgroundFileCheckTests(BackgroundFileCheckTests.IndexFixture indices)
    : IClassFixture<BackgroundFileCheckTests.IndexFixture>
{
    private const int DocumentCount = 4_000;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Two indexes with every common kind of file, copied by each test that damages one.</summary>
    public sealed class IndexFixture : IDisposable
    {
        private readonly TestDirectoryFixture _root = new();
        private int _copies;

        public IndexFixture()
        {
            Build(Loose, compound: false);
            Build(Compound, compound: true);
        }

        private string Loose => Path.Combine(_root.Path, "loose");
        private string Compound => Path.Combine(_root.Path, "compound");

        internal string Copy(bool compound = false)
        {
            string target = NewPath();
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(compound ? Compound : Loose))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            return target;
        }

        internal string NewPath() => Path.Combine(_root.Path, $"copy-{Interlocked.Increment(ref _copies)}");

        public void Dispose() => _root.Dispose();

        private static void Build(string path, bool compound)
        {
            using var directory = new MMapDirectory(path);
            using var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                Schema = FieldUsageSchemas.SortAndFacet,
                DurableCommits = false, UseCompoundFile = compound, StoreTermVectors = true, MaxBufferedDocs = DocumentCount * 2,
            });
            var random = new Random(66); // NOSONAR: S2245, a seeded generator makes the index reproducible; nothing here is security-sensitive.
            for (int id = 0; id < DocumentCount; id++)
            {
                var vector = new float[16];
                for (int i = 0; i < vector.Length; i++)
                    vector[i] = random.NextSingle();
                var document = new LeanDocument();
                document.Add(new TextField("body", $"common unique{id:x8} {random.NextInt64():x16} {random.NextInt64():x16}"));
                document.Add(new StringField("name", $"name-{random.NextInt64():x16}", stored: true));
                document.Add(new NumericField("price", random.NextDouble()));
                document.Add(new Int64Field("count", random.NextInt64()));
                document.Add(new VectorField("vector", vector));
                writer.AddDocument(document);
            }

            writer.Commit();
            writer.DeleteDocuments(new TermQuery("body", "unique00000001"));
            writer.Commit();
        }
    }

    [Theory(DisplayName = "File check: Damage in any large file is reported, and in a small one refused")]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public void DamageInEveryFile_IsFound(double position)
    {
        var fileNames = CheckedFiles(indices.Copy());
        Assert.Contains(fileNames, static name => name.EndsWith(".dic", StringComparison.Ordinal));
        Assert.True(fileNames.Length >= 10, string.Join(", ", fileNames));

        int reported = 0;
        foreach (string fileName in fileNames)
        {
            string path = indices.Copy();
            string file = Path.Combine(path, fileName);
            FlipBodyByte(file, position);

            var damaged = new ConcurrentQueue<DamagedFile>();
            InvalidDataException? refused = null;
            try { OpenAndWait(path, new IndexSearcherConfig { FileDamaged = damaged.Enqueue }); }
            catch (InvalidDataException exception) { refused = exception; }

            if (refused is not null)
            {
                Assert.Contains(
                    fileName.EndsWith(".del", StringComparison.Ordinal) ? "deletion state is invalid" : fileName,
                    refused.Message, StringComparison.Ordinal);
                Assert.True(new FileInfo(file).Length <= IndexRecovery.FullyReadBytes || fileName.EndsWith(".fln", StringComparison.Ordinal),
                    $"Opening refused {fileName}, which should have been checked in the background.");
                continue;
            }

            Assert.Equal(fileName, Assert.Single(damaged).FileName);
            reported++;
        }

        Assert.True(reported >= 5, $"Only {reported} files were large enough to be checked in the background.");
    }

    [Fact(DisplayName = "File check: A changed bit anywhere in a segment's files is found")]
    public void ChangedBit_Anywhere_IsFound()
    {
        string path = indices.NewPath();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = false }))
        {
            for (int i = 0; i < 3; i++)
                writer.AddDocument(ModelDocument.Create(i).ToLeanDocument());
            writer.Commit();
        }

        var missed = new List<string>();
        int files = 0;
        foreach (string file in Directory.GetFiles(path, "seg_0.*").Where(static file => Path.GetExtension(file) != ".json"))
        {
            files++;
            byte[] valid = File.ReadAllBytes(file);
            // Every bit of the header, which holds the version number, and one bit of each later byte.
            const int headerBits = 10 * 8;
            var bits = Enumerable.Range(0, headerBits)
                .Concat(Enumerable.Range(headerBits / 8, valid.Length - headerBits / 8).Select(static offset => offset * 8 + offset % 8));
            foreach (int bit in bits.Where(bit => bit / 8 >= IndexHarness.UncheckedBytes(file)))
            {
                int offset = bit / 8;
                byte[] damaged = (byte[])valid.Clone();
                damaged[offset] ^= (byte)(1 << (bit % 8));
                File.WriteAllBytes(file, damaged);
                var reported = new ConcurrentQueue<DamagedFile>();
                try
                {
                    OpenAndWait(path, new IndexSearcherConfig { FileDamaged = reported.Enqueue });
                    if (reported.IsEmpty)
                        missed.Add($"{Path.GetFileName(file)} at {offset}");
                }
                catch (InvalidDataException)
                {
                    // Small files are read, and refused, when the searcher opens.
                }
            }
            File.WriteAllBytes(file, valid);
        }

        Assert.True(files > 10, $"Only {files} files were checked.");
        Assert.Empty(missed);
        var falseAlarms = new ConcurrentQueue<DamagedFile>();
        OpenAndWait(path, new IndexSearcherConfig { FileDamaged = falseAlarms.Enqueue });
        Assert.Empty(falseAlarms);
    }

    [Theory(DisplayName = "File check: Damage inside a compound file is reported with the member's name")]
    [InlineData(".fdt")]
    [InlineData(".pos")]
    public void DamagedCompoundMember_IsReported(string suffix)
    {
        string path = indices.Copy(compound: true);
        string container = Assert.Single(Directory.GetFiles(path, "*.cfs"));
        string member = Path.GetFileNameWithoutExtension(container) + suffix;
        long middle;
        using (var directory = new MMapDirectory(path))
        {
            using var input = new CompoundSegmentFileSource(directory, Path.GetFileNameWithoutExtension(container)).OpenInput(member);
            byte[] contents = input.ReadBytes((int)input.Length);
            middle = File.ReadAllBytes(container).AsSpan().IndexOf(contents) + contents.Length / 2;
        }

        FlipByte(container, middle);

        var damaged = new ConcurrentQueue<DamagedFile>();
        OpenAndWait(path, new IndexSearcherConfig { FileDamaged = damaged.Enqueue });

        var file = Assert.Single(damaged);
        Assert.Equal(Path.GetFileName(container), file.FileName);
        Assert.StartsWith(member + ": ", file.Reason, StringComparison.Ordinal);
        Assert.Equal(path, file.DirectoryPath);
    }

    [Theory(DisplayName = "File check: Healthy files are read once and never reported")]
    [InlineData(false)]
    [InlineData(true)]
    public void HealthyFiles_AreReadOnce(bool compound)
    {
        string path = indices.Copy(compound);
        using var directory = new MMapDirectory(path);
        var damaged = new ConcurrentQueue<DamagedFile>();
        var config = new IndexSearcherConfig { FileDamaged = damaged.Enqueue };
        OpenAndWait(directory, config);

        string[] files = compound ? [Path.GetFileName(Assert.Single(Directory.GetFiles(path, "*.cfs")))] : CheckedFiles(path);
        Assert.All(files, name => Assert.True(IsRecorded(directory, name), name));

        // Damage that keeps the size and time cannot be noticed without reading the file again.
        string largest = files.MaxBy(name => new FileInfo(Path.Combine(path, name)).Length)!;
        DamageUnnoticed(Path.Combine(path, largest));
        OpenAndWait(directory, config);
        Assert.Empty(damaged);

        // A changed time means a different file, which is read again.
        File.SetLastWriteTimeUtc(Path.Combine(path, largest), DateTime.UtcNow.AddMinutes(1));
        OpenAndWait(directory, config);
        Assert.Equal(largest, Assert.Single(damaged).FileName);

        // Known damage is not reported again.
        OpenAndWait(directory, config);
        Assert.Single(damaged);
    }

    [Fact(DisplayName = "File check: Files this process wrote are not read back")]
    public void FilesWrittenHere_AreAlreadyChecked()
    {
        string path = indices.Copy();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, DurableCommits = false });
        var before = CheckedFiles(path).ToHashSet(StringComparer.Ordinal);
        var document = new LeanDocument();
        document.Add(new TextField("body", "common"));
        document.Add(new NumericField("price", 1));
        writer.AddDocument(document);
        writer.Commit();

        var written = CheckedFiles(path).Where(name => !before.Contains(name)).ToArray();
        Assert.NotEmpty(written);
        Assert.All(written, name => Assert.True(IsRecorded(directory, name), name));
    }

    [Theory(DisplayName = "File check: A file changed between being written and being committed is read")]
    [InlineData(true)]
    [InlineData(false)]
    public void FilesChangedBeforeTheCommit_AreRead(bool compound)
    {
        string path = indices.NewPath();
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = compound });
        for (int i = 0; i < 9_000; i++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", $"common word{i} other{i % 700}"));
            writer.AddDocument(document);
        }

        Assert.NotEmpty(writer.GetNrtSegments());
        string file = LargeFile(path, compound ? ".cfs" : ".pos");
        if (compound)
            FlipByte(file, MiddleOfMember(directory, file, ".pos"));
        else
            FlipBodyByte(file, 0.5);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        writer.Commit();

        var damaged = new ConcurrentQueue<DamagedFile>();
        OpenAndWait(directory, new IndexSearcherConfig { FileDamaged = damaged.Enqueue });
        Assert.Equal(Path.GetFileName(file), Assert.Single(damaged).FileName);
    }

    [Fact(DisplayName = "File check: Opening a writer still refuses a damaged file")]
    public void Writer_ChecksEverythingFirst()
    {
        string path = indices.Copy();
        FlipBodyByte(LargeFile(path, ".pos"), 0.5);

        using var directory = new MMapDirectory(path);
        Assert.Throws<InvalidDataException>(() => new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }));
    }

    [Theory(DisplayName = "Setting effect: FileCheckMode decides when damage is found")]
    [InlineData(FileCheckMode.Background, false, true)]
    [InlineData(FileCheckMode.OnOpen, true, false)]
    [InlineData(FileCheckMode.Off, false, false)]
    public void Mode_DecidesWhenDamageIsFound(FileCheckMode mode, bool refused, bool reported)
    {
        string path = indices.Copy();
        FlipBodyByte(LargeFile(path, ".pos"), 0.5);
        var damaged = new ConcurrentQueue<DamagedFile>();
        var config = new IndexSearcherConfig { FileCheckMode = mode, FileDamaged = damaged.Enqueue };

        if (refused)
            Assert.Throws<InvalidDataException>(() => OpenAndWait(path, config));
        else
            OpenAndWait(path, config);

        Assert.Equal(reported, !damaged.IsEmpty);
    }

    [Theory(DisplayName = "Setting effect: DamagedFilePolicy decides whether searches continue")]
    [InlineData(DamagedFilePolicy.Report)]
    [InlineData(DamagedFilePolicy.FailSearches)]
    public void Policy_DecidesWhetherSearchesContinue(DamagedFilePolicy policy)
    {
        string path = indices.Copy();
        string file = LargeFile(path, ".tvd");
        FlipBodyByte(file, 0.5);
        using var directory = new MMapDirectory(path);

        // The second searcher learns of the damage from the first one's check.
        for (int i = 0; i < 2; i++)
        {
            using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { DamagedFilePolicy = policy });
            Assert.True(searcher.FileChecker!.Wait(Patience));
            if (policy == DamagedFilePolicy.Report)
            {
                Assert.Equal(DocumentCount - 1, searcher.Search(new TermQuery("body", "common"), 5).TotalHits);
                continue;
            }

            var failure = Assert.Throws<InvalidDataException>(() => searcher.Search(new TermQuery("body", "common"), 5));
            Assert.Contains(Path.GetFileName(file), failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact(DisplayName = "Setting effect: FileCheckMegabytesPerSecond slows the check, and closing does not wait for it")]
    public void SpeedLimit_SlowsTheCheckButNotClosing()
    {
        string path = indices.Copy();
        double megabytes = CheckedFiles(path).Sum(name => new FileInfo(Path.Combine(path, name)).Length) / 1e6;
        Assert.True(megabytes > 1.5, $"{megabytes} MB is too little to time.");

        using var directory = new MMapDirectory(path);
        using (var slow = new IndexSearcher(directory, new IndexSearcherConfig { FileCheckMegabytesPerSecond = 1 }))
        {
            Assert.False(slow.FileChecker!.Wait(TimeSpan.FromMilliseconds(300)));
            var closing = Stopwatch.StartNew();
            slow.Dispose();
            Assert.True(slow.FileChecker.Wait(TimeSpan.Zero));
            Assert.True(closing.Elapsed < TimeSpan.FromMilliseconds(500), $"Closing took {closing.Elapsed}.");
        }

        Assert.Equal(0, directory.GetFileResourceSnapshot().FileLeases);
        using var unlimited = new IndexSearcher(directory, new IndexSearcherConfig { FileCheckMegabytesPerSecond = 0 });
        var elapsed = Stopwatch.StartNew();
        Assert.True(unlimited.FileChecker!.Wait(Patience));
        Assert.True(elapsed.Elapsed.TotalSeconds < megabytes, $"The unlimited check took {elapsed.Elapsed}.");
        Assert.All(CheckedFiles(path), name => Assert.True(IsRecorded(directory, name), name));
    }

    [Theory(DisplayName = "File check: Indexes written by older versions raise no false alarm")]
    [InlineData(HistoricalIndexFixture.Version200Loose)]
    [InlineData(HistoricalIndexFixture.Version230Loose)]
    [InlineData(HistoricalIndexFixture.Version230Compound)]
    [InlineData(HistoricalIndexFixture.Version300CurrentLoose)]
    public void OlderIndexes_RaiseNoFalseAlarm(HistoricalIndexFixture fixture)
    {
        string path = HistoricalIndexFixtures.Extract(fixture, indices.NewPath());
        using var directory = new MMapDirectory(path);

        // Forgetting what opening read makes the background check read every file itself.
        var record = directory.CheckedFiles;
        var damaged = new ConcurrentQueue<DamagedFile>();
        record.ReadGate.Wait();
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { FileDamaged = damaged.Enqueue });
        record.Prune([]);
        record.ReadGate.Release();

        Assert.True(searcher.FileChecker!.Wait(Patience));
        Assert.Empty(damaged);
        Assert.Contains(Directory.GetFiles(path), file => IsRecorded(directory, Path.GetFileName(file)));
    }

    [Fact(DisplayName = "File check: A file that cannot be read is not called damaged and is tried again")]
    public void UnreadableFile_IsTriedAgain()
    {
        string path = indices.Copy();
        string file = LargeFile(path, ".pos");
        string name = Path.GetFileName(file);
        using var directory = new MMapDirectory(path);
        var damaged = new ConcurrentQueue<DamagedFile>();
        var config = new IndexSearcherConfig { FileDamaged = damaged.Enqueue };

        directory.CheckedFiles.ReadGate.Wait();
        using (var searcher = new IndexSearcher(directory, config))
        {
            File.Move(file, file + ".away");
            directory.CheckedFiles.ReadGate.Release();
            Assert.True(searcher.FileChecker!.Wait(Patience));
        }

        Assert.Empty(damaged);
        File.Move(file + ".away", file);
        Assert.False(IsRecorded(directory, name));
        OpenAndWait(directory, config);
        Assert.True(IsRecorded(directory, name));
        Assert.Empty(damaged);
    }

    [Fact(DisplayName = "File check: Closing the directory first stops the check")]
    public void ClosingTheDirectory_StopsTheCheck()
    {
        var directory = new MMapDirectory(indices.Copy());
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { FileCheckMegabytesPerSecond = 1 });
        directory.Dispose();

        Assert.True(searcher.FileChecker!.Wait(Patience));
    }

    [Theory(DisplayName = "File check: A backup refuses a damaged file and leaves the target alone")]
    [InlineData(false)]
    [InlineData(true)]
    public void Backup_RefusesDamagedFiles(bool compound)
    {
        string path = indices.Copy(compound);
        string file = compound ? Assert.Single(Directory.GetFiles(path, "*.cfs")) : LargeFile(path, ".pos");
        if (compound)
            FlipByte(file, new FileInfo(file).Length / 2);
        else
            FlipBodyByte(file, 0.5);
        string target = path + "-backup";

        var failure = Assert.Throws<InvalidDataException>(() => IndexBackup.Backup(path, target));

        Assert.Contains(Path.GetFileName(file), failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(target));
        IndexBackup.Backup(indices.Copy(compound), target);
        IndexBackup.ValidateBackup(target);
    }

    [Fact(DisplayName = "File check: A callback that throws or closes the searcher does no harm")]
    public void Callback_MayThrowOrCloseTheSearcher()
    {
        string path = indices.Copy();
        FlipBodyByte(LargeFile(path, ".pos"), 0.5);
        IndexSearcher? searcher = null;
        using var opened = new ManualResetEventSlim();
        searcher = new IndexSearcher(new MMapDirectory(path), new IndexSearcherConfig
        {
            FileDamaged = _ =>
            {
                opened.Wait(Patience);
                searcher!.Dispose();
                throw new InvalidOperationException("callback");
            },
        });
        opened.Set();

        Assert.True(searcher.FileChecker!.Wait(Patience));
    }

    [Theory(DisplayName = "File check: A callback may use the manager while the manager lets go of the searcher")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Callback_MayUseTheManagerWhileItReleasesTheSearcher(bool refresh, bool dispose)
    {
        string path = indices.Copy();
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        FlipBodyByte(LargeFile(path, ".pos"), 0.5);
        using var called = new ManualResetEventSlim();
        using var releasing = new ManualResetEventSlim();
        SearcherManager? manager = null;
        int calls = 0;
        var config = new IndexSearcherConfig
        {
            FileDamaged = _ =>
            {
                if (Interlocked.Increment(ref calls) != 1)
                    return;
                called.Set();
                releasing.Wait(Patience);
                // Long enough for the other thread to be waiting for this one.
                Thread.Sleep(300);
                manager!.GetDiagnostics();
                Record.Exception(() => manager.MaybeRefresh());
                if (dispose)
                    manager.Dispose();
            },
        };
        manager = new SearcherManager(new MMapDirectory(path), new SearcherManagerConfig { SearcherConfig = config, RefreshInterval = TimeSpan.FromHours(1) });
        Assert.True(called.Wait(Patience));
        if (refresh)
        {
            writer.AddDocument(new LeanDocument());
            writer.Commit();
        }

        var release = new Thread(() =>
        {
            releasing.Set();
            if (refresh)
                manager.MaybeRefresh();
            else
                manager.Dispose();
        }) { IsBackground = true };
        release.Start();

        Assert.True(release.Join(TimeSpan.FromSeconds(20)), "The manager and the callback wait for each other.");
        manager.Dispose();
    }

    private static void OpenAndWait(string path, IndexSearcherConfig config)
    {
        using var directory = new MMapDirectory(path);
        OpenAndWait(directory, config);
    }

    private static void OpenAndWait(MMapDirectory directory, IndexSearcherConfig config)
    {
        using var searcher = new IndexSearcher(directory, config);
        Assert.Equal(config.FileCheckMode == FileCheckMode.Background, searcher.FileChecker is not null);
        Assert.True(searcher.FileChecker?.Wait(Patience) ?? true);
    }

    private static bool IsRecorded(MMapDirectory directory, string fileName)
        => directory.CheckedFiles.TryGet(fileName, FileStamp.Of(Path.Combine(directory.DirectoryPath, fileName)), out string? damage)
            && damage is null;

    /// <summary>The files of the last commit that have checksums.</summary>
    private static string[] CheckedFiles(string path)
    {
        string newestDeletes = Directory.GetFiles(path, "*.del").Select(Path.GetFileName).Max(StringComparer.Ordinal) ?? "";
        return Directory.GetFiles(path)
            .Where(static file => HasFrame(file))
            .Select(static file => Path.GetFileName(file))
            .Where(name => !name.EndsWith(".del", StringComparison.Ordinal) || name == newestDeletes)
            .Where(static name => CodecCatalog.Default.TryMatchFile(name, out var descriptor) && descriptor?.CurrentFormatVersion is not null)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool HasFrame(string file)
    {
        using var input = new IndexInput(file);
        return input.Length >= sizeof(int) && unchecked((uint)input.ReadInt32()) == CodecFileWriter.Magic;
    }

    private static string LargeFile(string path, string extension)
    {
        string file = Assert.Single(Directory.GetFiles(path, "*" + extension));
        Assert.True(new FileInfo(file).Length > IndexRecovery.FullyReadBytes, $"{file} is checked when opening.");
        return file;
    }

    private static void FlipBodyByte(string file, double position)
    {
        long start, length;
        using (var input = new IndexInput(file))
        using (var frame = CodecFileReader.Open(input))
            (start, length) = (frame.Metadata.BodyStart, frame.Metadata.BodyLength);
        FlipByte(file, start + (long)((length - 1) * position));
    }

    /// <summary>Where the middle of a large file is inside the compound file that holds it.</summary>
    private static long MiddleOfMember(MMapDirectory directory, string file, string extension)
    {
        byte[] middle = new byte[256];
        using (var compound = CompoundFileReader.Open(directory, Path.GetFileName(file)))
        using (var member = compound.OpenInput(directory, compound.FileNames.Single(name => name.EndsWith(extension, StringComparison.Ordinal))))
        {
            Assert.True(member.Length > IndexRecovery.FullyReadBytes);
            member.Seek(member.Length / 2);
            for (int i = 0; i < middle.Length; i++)
                middle[i] = member.ReadByte();
        }

        int offset = File.ReadAllBytes(file).AsSpan().IndexOf(middle);
        Assert.True(offset > 0);
        return offset;
    }

    private static void FlipByte(string file, long offset)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = offset;
        int value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 0x55));
    }

    private static void DamageUnnoticed(string file)
    {
        var time = File.GetLastWriteTimeUtc(file);
        FlipByte(file, new FileInfo(file).Length / 2);
        File.SetLastWriteTimeUtc(file, time);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexRecoveryDiagnosticsTests : IDisposable
{
    private static readonly ActivitySource TestSource = new("Rowles.LeanCorpus.Tests.RecoveryDiagnostics");
    private static readonly AsyncLocal<object?> MeasurementScope = new();

    private readonly string _root;
    private readonly object _scope = new();
    private readonly ConcurrentQueue<(string Instrument, long Value, string Tags)> _measurements = new();
    private readonly ConcurrentQueue<Activity> _activities = new();
    private readonly MeterListener _meterListener = new();
    private readonly ActivityListener _activityListener;
    private Activity? _testActivity;

    public IndexRecoveryDiagnosticsTests()
    {
        _root = RepositoryTemporaryStorage.NewPath("tests", "recovery_diagnostics_");
        Directory.CreateDirectory(_root);

        _meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Rowles.LeanCorpus" &&
                instrument.Name.StartsWith("leancorpus.index.recovery.", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            // Other tests recover indexes concurrently; keep only this test's measurements.
            if (!ReferenceEquals(MeasurementScope.Value, _scope))
                return;
            var text = string.Join(",", tags.ToArray().Select(static tag => $"{tag.Key}={tag.Value}"));
            _measurements.Enqueue((instrument.Name, value, text));
        });
        _meterListener.Start();

        _activityListener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name is "Rowles.LeanCorpus" or "Rowles.LeanCorpus.Tests.RecoveryDiagnostics",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _activities.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    // Async-local state set in a constructor need not flow into the test method, so each test opens
    // its own measurement scope and parent activity after building its fixture.
    private void BeginScope()
    {
        MeasurementScope.Value = _scope;
        _testActivity = TestSource.StartActivity("recovery-diagnostics-test")
            ?? throw new InvalidOperationException("The test activity was not sampled.");
    }

    public void Dispose()
    {
        _testActivity?.Dispose();
        _activityListener.Dispose();
        _meterListener.Dispose();
        MeasurementScope.Value = null;
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact(DisplayName = "Index Recovery: invalid data in the newest commit falls back and records the reason")]
    public void InvalidData_FallsBack_AndRecordsReason()
    {
        var (path, newSegment) = CreateIndexWithTwoCommits();
        string victim = LargestSegmentFile(path, newSegment);
        TruncateToHalf(victim);
        BeginScope();

        var result = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false);

        Assert.NotNull(result);
        Assert.True(result.WasFallback);
        var activity = RecoveryActivity();
        Assert.Equal("selected", activity.GetTagItem("index.recovery.outcome"));
        Assert.Equal(true, activity.GetTagItem("index.recovery.fallback"));
        var rejected = Assert.Single(activity.Events, static e => e.Name == "index.recovery.commit_rejected");
        var tags = rejected.Tags.ToDictionary(static tag => tag.Key, static tag => tag.Value);
        string described = string.Join(", ", tags.Select(static tag => $"{tag.Key}={tag.Value}"));
        Assert.True(Equals("invalid_data", tags["index.recovery.reason"]), described);
        Assert.Equal(Path.GetFileName(victim), tags["index.file_name"]);
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.index.recovery.commit_rejections" && m.Tags == "reason=invalid_data");
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.index.recovery.fallbacks");
    }

    [Fact(DisplayName = "Index Recovery: a missing segment file falls back with the missing-file reason")]
    public void MissingFile_FallsBack_WithMissingFileReason()
    {
        var (path, newSegment) = CreateIndexWithTwoCommits();
        File.Delete(Path.Combine(path, newSegment + ".seg"));
        BeginScope();

        var result = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false);

        Assert.NotNull(result);
        Assert.True(result.WasFallback);
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.index.recovery.commit_rejections" && m.Tags == "reason=missing_file");
        var rejected = Assert.Single(RecoveryActivity().Events, static e => e.Name == "index.recovery.commit_rejected");
        Assert.Contains(rejected.Tags, tag => tag.Key == "index.file_name" && Equals(tag.Value, newSegment + ".seg"));
    }

    [Theory(DisplayName = "Index Recovery: a mapping failure stops recovery without falling back or deleting files")]
    [InlineData(true)]
    [InlineData(false)]
    public void MappingFailure_StopsWithoutFallbackOrCleanup(bool forWriting)
    {
        var (path, newSegment) = CreateIndexWithTwoCommits();
        string[] newSegmentFiles = Directory.GetFiles(path, newSegment + ".*");
        BeginScope();
        IndexInput.MappingFaultForTesting.Value = file =>
            Path.GetFileName(file).StartsWith(newSegment + ".", StringComparison.Ordinal)
                ? new IOException("Out of memory", 48)
                : null;
        try
        {
            var error = Assert.Throws<IOException>(() => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: forWriting));

            Assert.IsNotType<InvalidDataException>(error);
            Assert.Contains("could not be validated", error.Message, StringComparison.Ordinal);
            Assert.Contains("mapping_failed", error.Message, StringComparison.Ordinal);
            var mapping = Assert.IsType<IndexInputMappingException>(error.InnerException);
            Assert.Equal(48, mapping.HResult);
            Assert.IsType<IOException>(mapping.InnerException);
        }
        finally
        {
            IndexInput.MappingFaultForTesting.Value = null;
        }

        // Writer-side recovery must not have treated the newer segment as an orphan.
        Assert.All(newSegmentFiles, file => Assert.True(File.Exists(file), $"{Path.GetFileName(file)} was deleted."));
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.index.recovery.refusals" && m.Tags == "outcome=mapping_failed");
        Assert.DoesNotContain(_measurements, static m => m.Instrument == "leancorpus.index.recovery.fallbacks");
        Assert.Equal("mapping_failed", RecoveryActivity().GetTagItem("index.recovery.outcome"));

        var recovered = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false);
        Assert.NotNull(recovered);
        Assert.False(recovered.WasFallback);
    }

    [Fact(DisplayName = "Index Recovery: a prepared commit that cannot be read, or that the caller refuses, stays as it is")]
    public void PreparedCommit_ThatCannotBeJudged_IsLeftAlone()
    {
        var (path, newSegment) = CreateIndexWithTwoCommits();
        File.Move(Path.Combine(path, "segments_2"), Path.Combine(path, "segments_2.pending"));
        string[] files = [.. Directory.GetFiles(path).Order(StringComparer.Ordinal)];
        IndexInput.MappingFaultForTesting.Value = file =>
            Path.GetFileName(file).StartsWith(newSegment + ".", StringComparison.Ordinal)
                ? new IOException("Out of memory", 48)
                : null;
        try
        {
            var error = Assert.Throws<IOException>(() => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: true));
            Assert.Contains("mapping_failed", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            IndexInput.MappingFaultForTesting.Value = null;
        }

        Assert.Equal(files, Directory.GetFiles(path).Order(StringComparer.Ordinal));

        var seen = new List<int>();
        Assert.Throws<NotSupportedException>(() => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: true, CodecCatalog.Default, commit =>
        {
            seen.Add(commit.Generation);
            if (commit.Generation == 2)
                throw new NotSupportedException("This commit cannot be changed.");
        }));
        Assert.Equal([1, 2], seen);
        Assert.Equal(files, Directory.GetFiles(path).Order(StringComparer.Ordinal));
    }

    [Theory(DisplayName = "Index Recovery: a file that has lost its beginning is damage, whichever file it is")]
    [InlineData(true)]
    [InlineData(false)]
    public void FileWithoutItsBeginning_IsDamage(bool versionsRecorded)
    {
        var (path, newSegment) = CreateIndexWithTwoCommits();
        if (!versionsRecorded)
        {
            // Segments from before their files' versions were recorded.
            string information = Path.Combine(path, newSegment + ".seg");
            var segment = SegmentInfo.ReadFrom(information);
            segment.FormatVersions = null;
            segment.WriteTo(information);
            // Nor did commits have the checksum of the segment information then.
            RewriteCommit(path, static commit => commit.SegmentStates = null);
        }

        // A query does without these when they are damaged, and the segment information is not a codec file.
        string[] others = [".seg", ".bkd", ".bkdl", ".hnsw", ".json"];
        string[] files = [.. Directory.GetFiles(path, newSegment + "*").Where(file => !others.Contains(Path.GetExtension(file)))];
        Assert.InRange(files.Length, 12, int.MaxValue);
        var missed = new List<string>();
        foreach (string file in files)
        {
            byte[] bytes = File.ReadAllBytes(file);
            byte[] damaged = [.. bytes];
            damaged.AsSpan(0, Math.Min(8, damaged.Length)).Clear();
            File.WriteAllBytes(file, damaged);

            if (IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false) is not { WasFallback: true })
                missed.Add("recovery " + Path.GetExtension(file));
            if (Record.Exception(() => IndexBackup.Backup(path, path + "-backup")) is not InvalidDataException)
                missed.Add("backup " + Path.GetExtension(file));
            File.WriteAllBytes(file, bytes);
        }

        Assert.Empty(missed);
        Assert.False(IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.WasFallback);
    }

    [Fact(DisplayName = "Index Recovery: a commit whose record contradicts itself is not selected")]
    public void CommitWithAFault_FallsBack()
    {
        var (path, _) = CreateIndexWithTwoCommits();
        RewriteCommit(path, static commit => commit.FieldAnalysisIdentities!["body"] = "");

        var recovered = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false);

        Assert.NotNull(recovered);
        Assert.True(recovered.WasFallback);
        Assert.Equal(1, recovered.Generation);
    }

    [Fact(DisplayName = "Index Recovery: when every commit is rejected the corruption message names each reason")]
    public void AllCommitsRejected_MessageNamesEachReason()
    {
        var (path, _) = CreateIndexWithTwoCommits();
        foreach (string commit in Directory.GetFiles(path, "segments_*")
                     .Where(static file => int.TryParse(Path.GetFileName(file)["segments_".Length..], out _)))
            File.WriteAllText(commit, "{corrupt commit");
        BeginScope();

        var error = Assert.Throws<InvalidDataException>(() => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false));

        Assert.Contains("is corrupt", error.Message, StringComparison.Ordinal);
        Assert.Contains("Rejected: segments_", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, error.Message.Split("invalid_data").Length - 1);
        Assert.Contains("segments_1", error.Message, StringComparison.Ordinal);
        Assert.Contains("segments_2", error.Message, StringComparison.Ordinal);
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.index.recovery.refusals" && m.Tags == "outcome=corrupt");
        Assert.Equal("corrupt", RecoveryActivity().GetTagItem("index.recovery.outcome"));
    }

    [Fact(DisplayName = "Index Input: a mapping failure after open is reported as a mapping exception")]
    public void IndexInput_MappingFailure_IsDistinct()
    {
        string file = Path.Combine(_root, "mapped.bin");
        File.WriteAllBytes(file, new byte[4096]);
        IndexInput.MappingFaultForTesting.Value = static _ => new IOException("Out of memory", 48);
        try
        {
            var error = Assert.Throws<IndexInputMappingException>(() => new IndexInput(file));
            Assert.IsAssignableFrom<IOException>(error);
            Assert.Contains("mapped.bin", error.Message, StringComparison.Ordinal);
            Assert.Equal(file, error.FilePath);
        }
        finally
        {
            IndexInput.MappingFaultForTesting.Value = null;
        }

        using var input = new IndexInput(file);
        Assert.Equal(4096, input.Length);
    }

    /// <summary>Changes the second commit of an index.</summary>
    private static void RewriteCommit(string path, Action<CommitData> change)
    {
        string file = Path.Combine(path, "segments_2");
        var commit = JsonSerializer.Deserialize(CommitFileFormat.ReadJson(file), LeanCorpusJsonContext.Default.CommitData)!;
        change(commit);
        File.WriteAllText(file, CommitFileFormat.Wrap(JsonSerializer.Serialize(commit, LeanCorpusJsonContext.Default.CommitData)));
    }

    private (string Path, string NewSegment) CreateIndexWithTwoCommits()
    {
        string path = Path.Combine(_root, "index-" + Guid.NewGuid().ToString("N"));
        var config = new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, UseCompoundFile = false, DeletionPolicy = new KeepLastNCommitsPolicy(2) };
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, config))
        {
            writer.AddDocument(Document("first"));
            writer.Commit();
            writer.AddDocument(Document("second"));
            writer.Commit();
        }

        // Hide the newest commit to learn which segment only it references.
        var latest = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!;
        File.Move(latest.CommitFilePath, latest.CommitFilePath + ".hold");
        var older = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!;
        File.Move(latest.CommitFilePath + ".hold", latest.CommitFilePath);
        Assert.NotEqual(latest.Generation, older.Generation);
        return (path, latest.SegmentIds.Except(older.SegmentIds).Single());
    }

    private static string LargestSegmentFile(string path, string segment)
        => Directory.GetFiles(path, segment + ".*")
            .Where(static file => !file.EndsWith(".seg", StringComparison.Ordinal))
            .OrderByDescending(static file => new FileInfo(file).Length)
            .First();

    private static void TruncateToHalf(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite);
        stream.SetLength(stream.Length / 2);
    }

    private Activity RecoveryActivity()
        => _activities.Last(activity => activity.OperationName == "leancorpus.index.recovery"
            && activity.TraceId == _testActivity!.TraceId);

    private static LeanDocument Document(string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("body", "recovery diagnostics body text for " + id));
        document.Add(new NumericField("weight", id.Length, stored: true));
        document.Add(new Int64Field("count", id.Length, stored: true));
        document.Add(new BinaryField("raw", new byte[] { 1, 2, 3 }));
        document.Add(new GeoPointField("place", 53.8, -1.55));
        document.Add(new VectorField("embedding", new ReadOnlyMemory<float>([1f, 0f, 0f, 0f])));
        return document;
    }
}

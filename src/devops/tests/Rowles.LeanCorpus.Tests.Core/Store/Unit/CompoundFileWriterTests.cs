using System.Text;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;

[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
public sealed class CompoundFileWriterTests : IDisposable
{
    private readonly string _path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"),
        "LeanCorpus_CompoundFileWriterTests", Guid.NewGuid().ToString("N"));

    public CompoundFileWriterTests() => Directory.CreateDirectory(_path);

    [Fact]
    public void Pack_DuplicateSources_RejectsBeforeChangingAnyFiles()
    {
        const string destination = "packed.cfs";
        File.WriteAllBytes(Path.Combine(_path, "member"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_path, destination), [4, 5]);
        File.WriteAllBytes(Path.Combine(_path, destination + ".tmp"), [6, 7]);

        var exception = Assert.Throws<InvalidDataException>(() =>
            CompoundFileWriter.Pack(_path, destination, ["member", "member"]));

        Assert.Contains("duplicate", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(_path, "member")));
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(Path.Combine(_path, destination)));
        Assert.Equal(new byte[] { 6, 7 }, File.ReadAllBytes(Path.Combine(_path, destination + ".tmp")));
        Assert.Equal(3, Directory.GetFiles(_path).Length);
    }

    [Fact]
    public void Pack_ExplicitDestination_PreservesSuppliedEntryOrderAndFormat()
    {
        const string destination = "container";
        string[] names = ["z.payload", "a.payload"];
        byte[][] payloads = [[1, 2], [3, 4, 5]];
        for (int i = 0; i < names.Length; i++)
            File.WriteAllBytes(Path.Combine(_path, names[i]), payloads[i]);
        File.WriteAllBytes(Path.Combine(_path, "unselected"), [9]);

        Assert.True(CompoundFileWriter.Pack(_path, destination, names));

        using (var stream = File.OpenRead(Path.Combine(_path, destination)))
        using (var reader = new BinaryReader(stream, Encoding.UTF8))
        {
            Assert.Equal(0x5346434C, reader.ReadInt32());
            Assert.Equal(1, reader.ReadInt32());
            Assert.Equal(2, reader.ReadInt32());
            foreach (string name in names)
            {
                Assert.Equal(name, reader.ReadString());
                Assert.True(reader.ReadInt64() > 0);
                Assert.True(reader.ReadInt64() > 0);
            }
        }
        using var directory = new MMapDirectory(_path);
        using var compound = CompoundFileReader.Open(directory, destination);
        for (int i = 0; i < names.Length; i++)
        {
            using var input = compound.OpenInput(directory, names[i]);
            Assert.Equal(payloads[i], input.ReadBytes(payloads[i].Length).ToArray());
            Assert.False(File.Exists(Path.Combine(_path, names[i])));
        }
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Path.Combine(_path, "unselected")));
        Assert.False(File.Exists(Path.Combine(_path, destination + ".tmp")));
    }

    [Fact]
    public void Pack_EmptySources_DoesNotChangeDestination()
    {
        const string destination = "empty.cfs";
        File.WriteAllBytes(Path.Combine(_path, destination), [1]);

        Assert.False(CompoundFileWriter.Pack(_path, destination, []));

        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(_path, destination)));
        Assert.Single(Directory.GetFiles(_path));
    }

    [Fact]
    public void Pack_ReportsCheckpointsInOrderAndMeasuresTheWork()
    {
        string[] names = ["a.payload", "b.payload", "c.payload"];
        for (int i = 0; i < names.Length; i++)
            File.WriteAllBytes(Path.Combine(_path, names[i]), new byte[(i + 1) * 100]);
        var checkpoints = new RecordingCheckpointSink();
        var statistics = new CompoundPackAccumulator();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        string[] published = CompoundInstruments(() =>
            Assert.True(CompoundFileWriter.Pack(_path, "measured.cfs", names, CompoundPackOrigin.Merge, statistics, checkpoints)));
        clock.Stop();

        Assert.Equal(
        [
            StoreCheckpoint.CompoundTemporaryClosed,
            StoreCheckpoint.CompoundPublished,
            StoreCheckpoint.CompoundLooseMembersDeleted,
        ], checkpoints.Reached);
        var totals = statistics.Snapshot();
        Assert.Equal(1, totals.Packs);
        Assert.Equal(3, totals.Members);
        Assert.Equal(600, totals.InputBytes);
        Assert.Equal(new FileInfo(Path.Combine(_path, "measured.cfs")).Length, totals.OutputBytes);
        // Writing a file takes more than a microsecond, and never longer than the whole call.
        Assert.InRange(totals.Elapsed, TimeSpan.FromMicroseconds(1), clock.Elapsed);
        Assert.Contains("leancorpus.store.compound.packs", published);
        Assert.Contains("leancorpus.store.compound.pack.duration", published);
    }

    [Fact]
    public void Pack_EmptySources_ReportsNoWork()
    {
        var checkpoints = new RecordingCheckpointSink();
        var statistics = new CompoundPackAccumulator();

        Assert.Empty(CompoundInstruments(() =>
            Assert.False(CompoundFileWriter.Pack(_path, "empty.cfs", [], CompoundPackOrigin.Flush, statistics, checkpoints))));

        Assert.False(File.Exists(Path.Combine(_path, "empty.cfs")));
        Assert.Empty(checkpoints.Reached);
        Assert.Equal(default, statistics.Snapshot());
    }

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_path);

    private sealed class RecordingCheckpointSink : IStoreCheckpointSink
    {
        public List<StoreCheckpoint> Reached { get; } = [];

        public void Reach(StoreCheckpoint checkpoint) => Reached.Add(checkpoint);
    }

    /// <summary>The compound instruments that this thread measured during the call; other tests pack at the same time.</summary>
    private static string[] CompoundInstruments(Action action)
    {
        int thread = Environment.CurrentManagedThreadId;
        var measured = new HashSet<string>(StringComparer.Ordinal);
        using var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Name.StartsWith("leancorpus.store.compound.", StringComparison.Ordinal))
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => Record(instrument));
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => Record(instrument));
        listener.Start();
        action();
        return [.. measured];

        void Record(System.Diagnostics.Metrics.Instrument instrument)
        {
            if (Environment.CurrentManagedThreadId == thread)
                measured.Add(instrument.Name);
        }
    }
}

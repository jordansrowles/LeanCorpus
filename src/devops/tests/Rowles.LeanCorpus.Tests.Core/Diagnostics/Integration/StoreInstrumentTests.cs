using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>
/// Store instruments (ADR055). The listener is process-wide and other tests run in parallel, so each
/// test looks for measurements carrying values only it produces rather than for exact totals.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Diagnostics)]
public sealed class StoreInstrumentTests : IDisposable
{
    private readonly string _dir;
    private readonly ConcurrentBag<Measurement> _measurements = [];
    private readonly MeterListener _listener = new();

    public StoreInstrumentTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "store_instruments_");
        Directory.CreateDirectory(_dir);
        _listener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Rowles.LeanCorpus" && instrument.Name.StartsWith("leancorpus.store.", StringComparison.Ordinal))
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    [Fact(DisplayName = "Store Instruments: Mapped Inputs, Shared Slices And Mappings Are Opened And Released")]
    public void MappedInputsSharedSlicesAndMappings_AreOpenedAndReleased()
    {
        const int length = 123_457;
        using var directory = new MMapDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "mapped.bin"), new byte[length]);

        var input = directory.OpenInput("mapped.bin");
        var slice = input.OpenSharedSlice(10, 100);
        slice.Dispose();
        input.Dispose();

        var observed = _measurements.ToArray();
        Assert.Contains(observed, static m => m.Is("leancorpus.store.inputs.opened", "kind", "mapped"));
        Assert.Contains(observed, static m => m.Is("leancorpus.store.inputs.opened", "kind", "shared_slice"));
        Assert.Contains(observed, static m => m.Is("leancorpus.store.inputs.active", "kind", "shared_slice") && m.HasValue(-1));
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.mapped_bytes.active" && m.HasValue(length));
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.mapped_bytes.active" && m.HasValue(-length));
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.mappings.created");
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.mapping.duration");
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.file_leases.acquired");
    }

    [Fact(DisplayName = "Store Instruments: Outputs Report Bytes, Buffer Flushes And Preallocation")]
    public void Outputs_ReportBytesBufferFlushesAndPreallocation()
    {
        const int written = 200_003;
        const long preallocation = 300_007;
        using (var output = new IndexOutput(Path.Combine(_dir, "output.bin"), preallocationSize: preallocation))
            output.WriteBytes(new byte[written]);

        var observed = _measurements.ToArray();
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.outputs.opened");
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.output.bytes" && m.HasValue(written));
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.output.preallocated_bytes" && m.HasValue(preallocation));
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.output.preallocated_written_bytes" && m.HasValue(written));
        Assert.Contains(observed, static m => m.Instrument == "leancorpus.store.output.buffer_flushes" && m.Value >= 3);
    }

    [Fact(DisplayName = "Store Instruments: A Leased Delete Is Deferred, Pending, Then Deleted")]
    public void LeasedDelete_IsDeferredPendingThenDeleted()
    {
        using var directory = new MMapDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "leased.bin"), new byte[64]);
        var input = directory.OpenInput("leased.bin");

        // Measurements arrive on the thread that makes them, so other tests' deletes can be told apart.
        int thread = Environment.CurrentManagedThreadId;
        directory.DeleteFile("leased.bin");
        Assert.True(File.Exists(Path.Combine(_dir, "leased.bin")));
        Assert.Single(_measurements, m => m.Thread == thread && m.Instrument == "leancorpus.store.deletes.deferred");
        Assert.DoesNotContain(_measurements, m => m.Thread == thread && m.Is("leancorpus.store.deletes", "result", "deleted"));

        _listener.RecordObservableInstruments();
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.store.deletes.pending" && m.Value >= 1);
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.store.file_leases.active" && m.Value >= 1);
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.store.lifetime_registry.directories" && m.Value >= 1);

        input.Dispose();
        Assert.False(File.Exists(Path.Combine(_dir, "leased.bin")));
        Assert.Single(_measurements, m => m.Thread == thread && m.Is("leancorpus.store.deletes", "result", "deleted"));
    }

    [Fact(DisplayName = "Store Instruments: A Disposal That Waits For An Operation Records The Wait")]
    public void DisposalThatWaitsForAnOperation_RecordsTheWait()
    {
        var drain = new OperationDrain();
        var scope = drain.Enter(new object());
        var disposer = new Thread(drain.BeginDisposeAndWait) { IsBackground = true, Name = "store-instrument-drain" };
        disposer.Start();
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((disposer.ThreadState & ThreadState.WaitSleepJoin) == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The disposing thread never waited.");
                Thread.Sleep(1);
            }
        }
        finally
        {
            scope.Dispose();
        }

        Assert.True(disposer.Join(TimeSpan.FromSeconds(10)));
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.store.drain.waits");
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.store.drain.wait.duration");
    }

    [Fact(DisplayName = "Store Instruments: Retries Are Tagged With Their Operation")]
    public void Retries_AreTaggedWithTheirOperation()
    {
        FileSystemDiagnostics.RecordRetry("move_directory", 7);

        Assert.Contains(_measurements, static m => m.Is("leancorpus.store.retries", "operation", "move_directory"));
        Assert.Contains(_measurements, static m => m.Is("leancorpus.store.retry.delay", "operation", "move_directory") && m.HasValue(7));
    }

    [Fact(DisplayName = "Store Instruments: Detailed Measurement Times Registry Lock Holds And Counts Read Sessions")]
    public void DetailedMeasurement_TimesRegistryLockHoldsAndCountsReadSessions()
    {
        using var directory = new MMapDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "detailed.bin"), new byte[256]);
        var before = FileSystemDiagnostics.GetSnapshot();

        using (FileSystemDiagnostics.BeginDetailedMeasurement())
        using (var input = directory.OpenInput("detailed.bin"))
        {
            var session = input.BeginReadSession();
            long position = 0;
            _ = session.ReadByte(ref position);
            session.Dispose();
        }

        var after = FileSystemDiagnostics.GetSnapshot();
        Assert.True(after.ReadSessionCount > before.ReadSessionCount);
        Assert.Contains(_measurements, static m => m.Instrument == "leancorpus.store.lifetime_registry.lock.hold.duration");
    }

    private void Add<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct
        => _measurements.Add(new Measurement(instrument.Name, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), tags.ToArray()));

    private sealed record Measurement(string Instrument, double Value, KeyValuePair<string, object?>[] Tags)
    {
        internal int Thread { get; } = Environment.CurrentManagedThreadId;

        internal bool Is(string instrument, string tag, string value)
            => Instrument == instrument && Tags.Any(pair => pair.Key == tag && Equals(pair.Value, value));

        // Measurements are whole-number counts, so the exact value is compared bit for bit.
        internal bool HasValue(double expected)
            => BitConverter.DoubleToInt64Bits(Value) == BitConverter.DoubleToInt64Bits(expected);
    }
}

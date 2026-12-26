using System.Collections.Concurrent;
using System.Diagnostics;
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

        // The other tests run on other threads.
        Assert.Equal([1], Values("leancorpus.store.inputs.opened", "mapped"));
        Assert.Equal([1], Values("leancorpus.store.inputs.opened", "shared_slice"));
        Assert.Equal([-1, 1], Values("leancorpus.store.inputs.active", "mapped"));
        Assert.Equal([-1, 1], Values("leancorpus.store.inputs.active", "shared_slice"));
        Assert.Equal([1], Values("leancorpus.store.mappings.created"));
        Assert.Equal([-1, 1], Values("leancorpus.store.mappings.active"));
        Assert.Equal([-length, length], Values("leancorpus.store.mapped_bytes.active"));
        Assert.Single(Values("leancorpus.store.mapping.duration"));
        Assert.Equal([1], Values("leancorpus.store.file_leases.acquired"));
    }

    [Fact(DisplayName = "Store Instruments: Outputs Report Bytes, Buffer Flushes And Preallocation")]
    public void Outputs_ReportBytesBufferFlushesAndPreallocation()
    {
        const int written = 200_003;
        const long preallocation = 300_007;
        using (var output = new IndexOutput(Path.Combine(_dir, "output.bin"), preallocationSize: preallocation))
            output.WriteBytes(new byte[written]);

        Assert.Equal([1], Values("leancorpus.store.outputs.opened"));
        Assert.Equal([written], Values("leancorpus.store.output.bytes"));
        Assert.Equal([preallocation], Values("leancorpus.store.output.preallocated_bytes"));
        Assert.Equal([written], Values("leancorpus.store.output.preallocated_written_bytes"));
        // Three full buffers of 65,536 bytes and the rest.
        Assert.Equal([4], Values("leancorpus.store.output.buffer_flushes"));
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
        var whole = Stopwatch.StartNew();
        disposer.Start();
        double seen;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((disposer.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The disposing thread never waited.");
                Thread.Sleep(1);
            }

            var waited = Stopwatch.StartNew();
            Thread.Sleep(50);
            seen = waited.Elapsed.TotalMilliseconds;
        }
        finally
        {
            scope.Dispose();
        }

        Assert.True(disposer.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal([1], Values("leancorpus.store.drain.waits", thread: disposer.ManagedThreadId));
        Assert.InRange(Assert.Single(Values("leancorpus.store.drain.wait.duration", thread: disposer.ManagedThreadId)), seen, whole.Elapsed.TotalMilliseconds);
    }

    [Fact(DisplayName = "Store Instruments: Retries Are Tagged With Their Operation")]
    public void Retries_AreTaggedWithTheirOperation()
    {
        string missing = Path.Combine(_dir, "missing");
        string target = Path.Combine(_dir, "target");
        (string Operation, Action Run)[] calls =
        [
            ("open", () => FileOpenRetry.OpenRead(missing).Dispose()),
            ("open", () => FileOpenRetry.OpenReadDelete(missing).Dispose()),
            ("delete", () => FileOpenRetry.Delete(_dir)),
            ("move", () => FileOpenRetry.Move(missing, target)),
            ("move_directory", () => FileOpenRetry.MoveDirectory(missing, target)),
            ("copy", () => FileOpenRetry.Copy(missing, target)),
            ("delete_directory", () => FileOpenRetry.DeleteDirectory(missing, recursive: true)),
        ];

        // All of these fail every time, and each is tried again five times, 200 milliseconds apart.
        using var system = PlatformFileSystem.OverrideForTesting(new TransientFailures());
        var threads = calls.Select(call => new Thread(() => Record.Exception(call.Run)) { IsBackground = true }).ToArray();
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));

        for (int i = 0; i < calls.Length; i++)
        {
            Assert.Equal([1, 1, 1, 1, 1], Values("leancorpus.store.retries", calls[i].Operation, threads[i].ManagedThreadId));
            Assert.Equal([200, 200, 200, 200, 200], Values("leancorpus.store.retry.delay", calls[i].Operation, threads[i].ManagedThreadId));
        }
    }

    [Fact(DisplayName = "Store Instruments: Detailed Measurement Times Registry Lock Holds And Counts Read Sessions")]
    public void DetailedMeasurement_TimesRegistryLockHoldsAndCountsReadSessions()
    {
        using var directory = new MMapDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "detailed.bin"), new byte[256]);
        var before = FileSystemDiagnostics.GetSnapshot();

        var elapsed = Stopwatch.StartNew();
        using (FileSystemDiagnostics.BeginDetailedMeasurement())
        using (var input = directory.OpenInput("detailed.bin"))
        {
            var session = input.BeginReadSession();
            long position = 0;
            _ = session.ReadByte(ref position);
            session.Dispose();
        }

        elapsed.Stop();
        var after = FileSystemDiagnostics.GetSnapshot();
        Assert.True(after.ReadSessionCount > before.ReadSessionCount);
        // The holds on this thread follow each other, so together they are no longer than the whole.
        double[] holds = Values("leancorpus.store.lifetime_registry.lock.hold.duration");
        Assert.NotEmpty(holds);
        Assert.All(holds, static hold => Assert.True(hold > 0));
        Assert.InRange(holds.Sum(), 0, elapsed.Elapsed.TotalMilliseconds);
    }

    /// <summary>What one thread, by default this one, measured with an instrument, in order of size.</summary>
    private double[] Values(string instrument, string? tag = null, int? thread = null)
        => [.. _measurements
            .Where(measurement => measurement.Instrument == instrument && measurement.Thread == (thread ?? Environment.CurrentManagedThreadId)
                && (tag is null || measurement.Tags.Any(pair => Equals(pair.Value, tag))))
            .Select(static measurement => measurement.Value).Order()];

    private sealed class TransientFailures : IPlatformFileSystem
    {
        public void SyncFile(string path) { }
        public DirectorySyncResult SyncDirectory(string path) => DirectorySyncResult.Succeeded;
        public bool IsTransient(Exception exception) => true;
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

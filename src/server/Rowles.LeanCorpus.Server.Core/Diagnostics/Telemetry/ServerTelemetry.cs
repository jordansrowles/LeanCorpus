using System.Diagnostics;
using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Core.Configuration;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// Owns the runtime telemetry switch. While off, nothing listens: engine readings go to the no-op collector, meters
/// have no listener and activity sources start no spans. Switching on attaches a <see cref="MeterListener"/> and an
/// <see cref="ActivityListener"/> and routes engine readings to a meter collector; switching off disposes them and
/// discards the history. Indexes never reopen, because every index already holds <see cref="Collector"/>.
/// </summary>
internal sealed class ServerTelemetry : IDisposable
{
    /// <summary>The meters whose instruments are collected.</summary>
    private readonly HashSet<string> _meterNames;

    /// <summary>The meter the engine readings of every index are recorded on.</summary>
    internal const string EngineMeterName = LeanCorpusTelemetry.MeterName;

    /// <summary>
    /// The name of the private meter a session's engine collector records on. It sits outside the
    /// <c>Rowles.LeanCorpus</c> prefix so a host exporter, even one subscribed by wildcard, never receives Server
    /// readings beside its own; the session reports them under <see cref="EngineMeterName"/>.
    /// </summary>
    internal const string SessionMeterName = "LeanCorpus.Server.TelemetrySession";

    /// <summary>The source of the Server's request spans.</summary>
    internal const string ServerSourceName = ServerTelemetryIdentity.ActivitySourceName;

    /// <summary>The source of the engine's storage spans, kept only when the host asks for them.</summary>
    internal const string StorageSourceName = LeanCorpusTelemetry.InvestigationActivitySourceName;

    /// <summary>The activity sources whose spans are summarised by default.</summary>
    internal static readonly string[] SourceNames = [ServerSourceName, LeanCorpusTelemetry.ActivitySourceName];

    private readonly TelemetryStateStore _store;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _toggle = new(1, 1);
    private readonly TimeSpan _interval;
    private readonly TimeSpan _retention;
    private readonly int _intervals;
    private readonly int _maximumSeries;
    private readonly int _maximumTraces;
    private readonly string[] _sources;
    private volatile Session? _session;
    private volatile string? _stateWarning;
    private int _disposed;

    private ServerTelemetry(string dataRoot, ServerCoreOptions options, TimeProvider time)
    {
        _store = new TelemetryStateStore(dataRoot);
        _time = time;
        _interval = options.TelemetryInterval;
        _retention = options.TelemetryRetention;
        _intervals = IntervalsFor(options.TelemetryRetention, options.TelemetryInterval);
        _maximumSeries = options.MaximumTelemetrySeries;
        _maximumTraces = options.MaximumTelemetryTraces;
        _meterNames = new HashSet<string>(options.AdditionalTelemetryMeterNames, StringComparer.Ordinal)
        {
            EngineMeterName, ServerTelemetryIdentity.MeterName
        };
        _sources = options.TelemetryStorageSpans ? [.. SourceNames, StorageSourceName] : SourceNames;
        AllowedByHost = options.AllowTelemetry;
    }

    /// <summary>The collector every index this server opens receives.</summary>
    internal SwitchableMetricsCollector Collector { get; } = new();

    /// <summary>Whether the host allows collection.</summary>
    internal bool AllowedByHost { get; }

    /// <summary>Whether collection is on.</summary>
    internal bool Enabled => _session is not null;

    /// <summary>Why the recorded switch was ignored at start, until the switch is next recorded.</summary>
    internal string? StateWarning => _stateWarning;

    /// <summary>
    /// Creates the telemetry service and, when collection was on before the last stop and the host allows it, switches
    /// it on again before any index opens.
    /// </summary>
    internal static async ValueTask<ServerTelemetry> OpenAsync(string dataRoot, ServerCoreOptions options, TimeProvider time, CancellationToken cancellationToken)
    {
        var telemetry = new ServerTelemetry(dataRoot, options, time);
        (bool enabled, string? warning) = await telemetry._store.LoadAsync(cancellationToken).ConfigureAwait(false);
        telemetry._stateWarning = warning;
        if (telemetry.AllowedByHost && enabled)
            telemetry.Start();
        return telemetry;
    }

    internal static int IntervalsFor(TimeSpan retention, TimeSpan interval) => (int)Math.Ceiling(retention / interval);

    /// <summary>
    /// Switches collection on or off and records the choice so it survives a restart. Returns <see langword="false"/>,
    /// changing nothing, when switching on is asked for and the host does not allow it.
    /// </summary>
    internal async ValueTask<bool> SetAsync(bool enabled, CancellationToken cancellationToken)
    {
        if (enabled && !AllowedByHost)
            return false;
        await _toggle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            // Record the choice first: if the write fails, the switch is unchanged and the caller sees the failure.
            await _store.SaveAsync(enabled, cancellationToken).ConfigureAwait(false);
            _stateWarning = null;
            if (enabled)
                Start();
            else
                Stop();
            return true;
        }
        finally
        {
            _toggle.Release();
        }
    }

    /// <summary>The switch state and how much history is kept.</summary>
    internal TelemetryStatusResponse Status()
    {
        Session? session = _session;
        return new TelemetryStatusResponse(
            session is not null,
            AllowedByHost,
            session?.Since,
            _interval.TotalMilliseconds,
            _retention.TotalMilliseconds,
            session?.History.SeriesCount ?? 0,
            _maximumSeries,
            session?.History.DroppedReadings ?? 0,
            session?.Traces.Count ?? 0,
            TelemetryHistory.MemoryBudget(_maximumSeries, _intervals),
            _stateWarning);
    }

    /// <summary>The retained readings that match <paramref name="request"/>.</summary>
    internal TelemetrySeriesResponse Series(TelemetrySeriesRequest request)
    {
        Session? session = _session;
        return session is null
            ? new TelemetrySeriesResponse(false, null, _interval.TotalMilliseconds, [])
            : new TelemetrySeriesResponse(true, session.Since, _interval.TotalMilliseconds, session.History.Read(request.Instrument, request.SinceUtc));
    }

    /// <summary>The retained span summaries, newest first.</summary>
    internal TelemetryTracesResponse Traces()
    {
        Session? session = _session;
        return session is null ? new TelemetryTracesResponse(false, []) : new TelemetryTracesResponse(true, session.Traces.Read());
    }

    /// <summary>Closes the current interval now instead of waiting for the timer.</summary>
    internal void RecordSearchDuration(double milliseconds, string index)
    {
        if (_session is { } session)
            session.History.Record(session.SearchByIndex, milliseconds, [new("index", index)]);
    }

    internal void CloseIntervalForTesting() => _session?.CloseInterval();

    /// <summary>Stops collecting without recording a change, so a restart restores the recorded state.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _toggle.Wait();
        try
        {
            Stop();
        }
        finally
        {
            _toggle.Release();
            _toggle.Dispose();
        }
    }

    private void Start()
    {
        if (_session is not null)
            return;
        var session = new Session(this);
        _session = session;
        Collector.Switch(session.Engine);
    }

    private void Stop()
    {
        Session? session = _session;
        if (session is null)
            return;
        // Readings stop first, so no engine call reaches the collector being disposed.
        Collector.Switch(null);
        _session = null;
        session.Dispose();
    }

    /// <summary>Creates the one private meter a session's engine collector records on, whatever name it asks for.</summary>
    private sealed class SessionMeterFactory : IMeterFactory
    {
        internal Meter? Meter { get; private set; }

        public Meter Create(MeterOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (Meter is not null)
                throw new InvalidOperationException("The telemetry session creates one engine meter.");
            Meter = new Meter(new MeterOptions(SessionMeterName) { Version = options.Version, Tags = options.Tags, Scope = this });
            return Meter;
        }

        public void Dispose() => Meter?.Dispose();
    }

    /// <summary>One period of collection: listeners, the engine collector and the history, all discarded together.</summary>
    private sealed class Session : IDisposable
    {
        private readonly object _closeLock = new();
        private readonly TimeProvider _time;
        private readonly MeterListener _meters;
        private readonly ActivityListener _activities;
        private readonly ITimer _timer;
        private readonly SessionMeterFactory _meterFactory;
        private DateTimeOffset _intervalStart;
        private bool _disposed;

        internal TelemetryInstrument SearchByIndex { get; } = new(ServerTelemetryIdentity.MeterName,
            "leancorpus.server.search.duration_by_index", "ms", TelemetryAggregation.Distribution, ServerTelemetryIdentity.Version);

        internal Session(ServerTelemetry owner)
        {
            _time = owner._time;
            Since = _intervalStart = _time.GetUtcNow();
            History = new TelemetryHistory(owner._maximumSeries, owner._intervals);
            Traces = new TelemetryTraceBuffer(owner._maximumTraces, owner._sources);

            // The engine collector records on a private meter. A host collector configured through the engine profile
            // records the same instruments on the shared engine meter, so those are left to the host: listening to both
            // would count every engine reading twice.
            _meterFactory = new SessionMeterFactory();
            Engine = new MeterMetricsCollector(_meterFactory);
            Meter sessionMeter = _meterFactory.Meter!;
            HashSet<string> engineInstruments = SessionInstrumentNames(sessionMeter);

            TelemetryHistory history = History;
            _meters = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, sessionMeter))
                        listener.EnableMeasurementEvents(instrument, TelemetryInstrument.From(instrument, EngineMeterName));
                    else if (owner._meterNames.Contains(instrument.Meter.Name)
                        && !(instrument.Meter.Name == EngineMeterName && engineInstruments.Contains(instrument.Name)))
                        listener.EnableMeasurementEvents(instrument, TelemetryInstrument.From(instrument));
                },
            };
            _meters.SetMeasurementEventCallback<double>((_, value, tags, state) => Record(history, state, value, tags));
            _meters.SetMeasurementEventCallback<float>((_, value, tags, state) => Record(history, state, value, tags));
            _meters.SetMeasurementEventCallback<long>((_, value, tags, state) => Record(history, state, value, tags));
            _meters.SetMeasurementEventCallback<int>((_, value, tags, state) => Record(history, state, value, tags));
            _meters.SetMeasurementEventCallback<short>((_, value, tags, state) => Record(history, state, value, tags));
            _meters.SetMeasurementEventCallback<byte>((_, value, tags, state) => Record(history, state, value, tags));
            _meters.SetMeasurementEventCallback<decimal>((_, value, tags, state) => Record(history, state, (double)value, tags));
            // Start also reports instruments created before this listener, so start-up instruments are collected.
            _meters.Start();

            TelemetryTraceBuffer traces = Traces;
            string[] sources = owner._sources;
            _activities = new ActivityListener
            {
                ShouldListenTo = source => Array.IndexOf(sources, source.Name) >= 0,
                // Asking for all data here never lowers another listener's sampling, so a host's own tracing keeps working.
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = traces.Add,
            };
            ActivitySource.AddActivityListener(_activities);

            _timer = _time.CreateTimer(static state => ((Session)state!).CloseInterval(), this, owner._interval, owner._interval);
        }

        internal DateTimeOffset Since { get; }

        internal TelemetryHistory History { get; }

        internal TelemetryTraceBuffer Traces { get; }

        internal MeterMetricsCollector Engine { get; }

        internal void CloseInterval()
        {
            lock (_closeLock)
            {
                if (_disposed)
                    return;
                _meters.RecordObservableInstruments();
                DateTimeOffset start = _intervalStart;
                _intervalStart = _time.GetUtcNow();
                History.Close(start);
            }
        }

        public void Dispose()
        {
            lock (_closeLock)
                _disposed = true;
            _timer.Dispose();
            _activities.Dispose();
            _meters.Dispose();
            Engine.Dispose();
            _meterFactory.Dispose();
        }

        /// <summary>The names of the instruments the engine collector created on <paramref name="meter"/>.</summary>
        private static HashSet<string> SessionInstrumentNames(Meter meter)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            using var probe = new MeterListener
            {
                InstrumentPublished = (instrument, _) =>
                {
                    if (ReferenceEquals(instrument.Meter, meter))
                        names.Add(instrument.Name);
                },
            };
            probe.Start();
            return names;
        }

        private static void Record(TelemetryHistory history, object? state, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (state is TelemetryInstrument instrument)
                history.Record(instrument, value, tags);
        }
    }
}

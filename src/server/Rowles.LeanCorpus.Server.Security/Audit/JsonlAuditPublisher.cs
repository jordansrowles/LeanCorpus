using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Security.Authentication;
using Rowles.LeanCorpus.Server.Security.Serialisation;

namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Writes audit events as JSON lines under the system root, rotating by size and removing old records.</summary>
/// <remarks>
/// <para>
/// Callers who are not signed in can cause as many records as they like. Their records have files of their own, with
/// their own limit, and are the first to go when records cannot be written.
/// </para>
/// <para>
/// Events are queued and written by a background loop so that audit I/O does not sit on the request path. The queue
/// is bounded and applies back-pressure while the log is writable.
/// </para>
/// <para>
/// Audit is best effort: a failing disk never blocks or fails the request being audited. Records that cannot be
/// written are kept in a bounded spool and retried; when the spool is full the oldest are dropped. Both counts are
/// reported by <see cref="Status"/>, logged, and published as metrics, so a loss is visible rather than silent.
/// </para>
/// </remarks>
public sealed class JsonlAuditPublisher : IAuditPublisher, IHostedService, IAsyncDisposable
{
    internal const string CorrelationHeader = "X-Correlation-ID";
    private const int MaximumNameLength = 256;
    private const int MaximumDetailLength = 1024;
    private readonly LeanCorpusSecurityOptions _options;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ILogger<JsonlAuditPublisher>? _logger;
    private readonly TimeProvider _time;
    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(4096)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private static readonly System.Diagnostics.Metrics.Meter Meter = new(Diagnostics.SecurityTelemetryIdentity.MeterName, Diagnostics.SecurityTelemetryIdentity.Version);
    private static readonly System.Diagnostics.Metrics.Counter<long> LostCounter = Meter.CreateCounter<long>("leancorpus.server.audit.lost", "{record}", "Audit records lost.");
    private static readonly System.Diagnostics.Metrics.Counter<long> WriteFailureCounter = Meter.CreateCounter<long>("leancorpus.server.audit.write_failures", "{failure}", "Failed audit writes.");
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromHours(1);

    // On Windows a file cannot be replaced while somebody reads it, which does not take long.
    private static readonly TimeSpan ExpiryRetryInterval = TimeSpan.FromMinutes(1);
    private readonly string _directory;
    private readonly Lock _statusGate = new();
    private AuditWriterStatus _status = new(0, 0, null, null);
    private Task? _writer;
    private ITimer? _expiry;
    private DateTimeOffset _nextInlineExpiry;

    /// <summary>Creates the publisher.</summary>
    public JsonlAuditPublisher(
        LeanCorpusSecurityOptions options,
        IHttpContextAccessor? httpContextAccessor = null,
        ILogger<JsonlAuditPublisher>? logger = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _directory = AuditDirectory(options);
        Storage.PrivateDirectory.Ensure(_directory, Path.GetFullPath(options.SystemRoot));
    }

    internal static string AuditDirectory(LeanCorpusSecurityOptions options) => Path.Combine(Path.GetFullPath(options.SystemRoot), "audit");

    /// <summary>Gets whether audit records are reaching the log, and how many are waiting or were lost since start.</summary>
    public AuditWriterStatus Status
    {
        get
        {
            lock (_statusGate)
                return _status;
        }
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        if (auditEvent.IsSuccessful && !_options.AuditReads && IsRead(auditEvent.Context.Operation))
            return;
        await EnqueueAsync(CreateEntry(auditEvent.Context, auditEvent.IsSuccessful, auditEvent.FailureCode, null), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records a security event that does not pass through the server core, such as a sign-in.</summary>
    public ValueTask PublishSecurityEventAsync(OperationKind operation, CallerIdentity caller, bool succeeded, string? failureCode, string? detail, CancellationToken cancellationToken = default)
    {
        OperationContext context = new(Guid.NewGuid().ToString("N"), operation, caller, _time.GetUtcNow());
        return EnqueueAsync(CreateEntry(context, succeeded, failureCode, detail), cancellationToken);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _writer ??= Task.Run(WriteLoopAsync, CancellationToken.None);
        if (_options.AuditRetention > TimeSpan.Zero && _expiry is null)
        {
            // The timer starts once it is in its field, because a removal that fails changes it.
            _expiry = _time.CreateTimer(static state => ((JsonlAuditPublisher)state!).RemoveExpiredOnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _expiry.Change(TimeSpan.Zero, ExpiryInterval);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await StopExpiryAsync().ConfigureAwait(false);
        _queue.Writer.TryComplete();
        if (_writer is not null)
            await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopExpiryAsync().ConfigureAwait(false);
        _queue.Writer.TryComplete();
        if (_writer is not null)
            await _writer.ConfigureAwait(false);
    }

    /// <summary>Stops the timer and waits for a removal that is under way.</summary>
    private async ValueTask StopExpiryAsync()
    {
        if (Interlocked.Exchange(ref _expiry, null) is { } expiry)
            await expiry.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask EnqueueAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (_writer is null)
        {
            // Not hosted (for example a unit test or an embedded host without hosted services): write inline.
            WriteInline(entry);
            return;
        }
        if (!_queue.Writer.TryWrite(entry))
        {
            try
            {
                await _queue.Writer.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                WriteInline(entry);
            }
        }
    }

    /// <summary>
    /// Writes one record on the caller's thread. With no writer to retry it, a failed write loses the record, which is
    /// counted and reported; the request still never fails because of the audit log.
    /// </summary>
    private void WriteInline(Entry entry)
    {
        if (_options.AuditRetention > TimeSpan.Zero && _time.GetUtcNow() >= _nextInlineExpiry)
        {
            _nextInlineExpiry = _time.GetUtcNow() + (RemoveExpired() ? ExpiryInterval : ExpiryRetryInterval);
        }
        try
        {
            WriteBatch([entry]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteFailureCounter.Add(1);
            _logger?.LogError(exception, "An audit record could not be written and there is no writer to retry it.");
            Lose(1);
            UpdateStatus(status => status with { LastFailureUtc = _time.GetUtcNow(), LastFailure = exception.Message });
        }
    }

    private Entry CreateEntry(OperationContext context, bool succeeded, string? failureCode, string? detail)
    {
        // A host-verified in-process caller describes the action; the request context, if any, belongs to its connection.
        InvocationCaller? invocation = InvocationCallerScope.Current;
        HttpContext? http = invocation is null ? _httpContextAccessor?.HttpContext : null;
        string? correlation = context.CorrelationId
            ?? invocation?.CorrelationId
            ?? http?.Request.Headers[CorrelationHeader].FirstOrDefault()
            ?? Activity.Current?.TraceId.ToString();
        AuditRecord record = new(
            _time.GetUtcNow(),
            context.RequestId,
            Cut(correlation, 128),
            context.Operation.ToString(),
            Cut(context.IndexName, MaximumNameLength),
            Cut(context.Caller.SubjectId, MaximumNameLength),
            context.Caller.AuthenticationScheme,
            context.Caller.Roles,
            invocation?.Transport ?? Transport(http),
            invocation is null ? http?.Connection.RemoteIpAddress?.ToString() : invocation.RemoteAddress,
            succeeded,
            failureCode,
            Cut(detail ?? (succeeded ? null : http?.Items[LeanCorpusAuthenticationDefaults.ApiKeyRejectionItem] as string), MaximumDetailLength));
        return new Entry(record, context.Caller.IsAuthenticated ? AuditFileSet.SignedIn : AuditFileSet.Unauthenticated);
    }

    /// <summary>
    /// Shortens text that a caller supplied. Callers need not be signed in to be recorded, so without a limit a few
    /// large requests could rotate every older record out of the log.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    private static string? Cut(string? text, int maximum)
    {
        if (text is null || text.Length <= maximum)
            return text;
        return text[..(char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum)];
    }

    internal static string Transport(HttpContext? http)
    {
        if (http is null)
            return "internal";
        if (http.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true)
            return "grpc";
        return http.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase) ? "rest" : "studio";
    }

    private static bool IsRead(OperationKind operation) => operation is
        OperationKind.ReadHealth or OperationKind.ReadReadiness or OperationKind.ListIndexes or OperationKind.ReadIndexMetadata
        or OperationKind.Search or OperationKind.Scan or OperationKind.Inspect or OperationKind.ReadDiagnostics or OperationKind.ReadAudit
        or OperationKind.ReadOperations or OperationKind.ReadTelemetry or OperationKind.ReadCapabilities or OperationKind.ReadCluster
        or OperationKind.ReadShards;

    private async Task WriteLoopAsync()
    {
        List<Entry> pending = new(256);
        ChannelReader<Entry> reader = _queue.Reader;
        TimeSpan retryDelay = TimeSpan.Zero;
        while (true)
        {
            if (pending.Count == 0 && !await reader.WaitToReadAsync().ConfigureAwait(false))
                return;
            // While writes fail the queue keeps draining into the spool, so callers are never held up by the disk.
            int limit = retryDelay == TimeSpan.Zero ? 256 : int.MaxValue;
            while (pending.Count < limit && reader.TryRead(out Entry entry))
                pending.Add(entry);
            Spool(pending);
            try
            {
                WriteBatch(pending);
                retryDelay = TimeSpan.Zero;
                UpdateStatus(status => status with { PendingRecords = 0 });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                WriteFailureCounter.Add(1);
                if (reader.Completion.IsCompleted)
                {
                    // Stopping: there is no later attempt, so the spool is lost.
                    _logger?.LogError(exception, "Audit stopped with {Count} records that could not be written.", pending.Count);
                    Lose(pending.Count);
                    UpdateStatus(status => status with { PendingRecords = 0, LastFailureUtc = _time.GetUtcNow(), LastFailure = exception.Message });
                    return;
                }
                if (retryDelay == TimeSpan.Zero)
                    _logger?.LogError(exception, "Writing {Count} audit records failed; they are kept and retried.", pending.Count);
                UpdateStatus(status => status with { PendingRecords = pending.Count, LastFailureUtc = _time.GetUtcNow(), LastFailure = exception.Message });
                retryDelay = retryDelay == TimeSpan.Zero ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaximumRetryDelay.Ticks));
                await Task.Delay(retryDelay).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Drops the oldest records beyond the spool limit, counting them as lost. Records of callers who are not signed
    /// in go first, so that such callers cannot use a full disk to hide what signed-in users did.
    /// </summary>
    private void Spool(List<Entry> pending)
    {
        int excess = pending.Count - _options.MaximumPendingAuditRecords;
        if (excess <= 0)
            return;
        int unauthenticated = 0;
        pending.RemoveAll(entry => entry.Files == AuditFileSet.Unauthenticated && unauthenticated < excess && ++unauthenticated > 0);
        pending.RemoveRange(0, excess - unauthenticated);
        _logger?.LogError("The audit spool is full; {Count} of the oldest records were dropped.", excess);
        Lose(excess);
    }

    private void Lose(int count)
    {
        if (count <= 0)
            return;
        LostCounter.Add(count);
        UpdateStatus(status => status with { LostRecords = status.LostRecords + count });
    }

    private void UpdateStatus(Func<AuditWriterStatus, AuditWriterStatus> change)
    {
        lock (_statusGate)
            _status = change(_status);
    }

    private readonly Lock _fileGate = new();

    /// <summary>Writes the entries and removes them from the list. Entries that could not be written stay in it.</summary>
    private void WriteBatch(List<Entry> entries)
    {
        Exception? failure = null;
        foreach (AuditFileSet files in AuditFileSet.All)
        {
            try
            {
                if (Append(files, entries.Where(entry => entry.Files == files)))
                    entries.RemoveAll(entry => entry.Files == files);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failure ??= exception;
            }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private bool Append(AuditFileSet files, IEnumerable<Entry> entries)
    {
        StringBuilder lines = new();
        foreach (Entry entry in entries)
            lines.Append(JsonSerializer.Serialize(entry.Record, AuditJsonContext.Default.AuditRecord)).Append('\n');
        if (lines.Length == 0)
            return false;
        byte[] bytes = Encoding.UTF8.GetBytes(lines.ToString());
        lock (_fileGate)
        {
            string active = files.ActivePath(_directory);
            RotateIfNeeded(files, active, bytes.Length);
            using FileStream stream = new(active, FileMode.Append, FileAccess.Write, FileShare.Read);
            long start = stream.Position;
            if (start == 0)
                MakePrivate(active);
            try
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Cut off whatever part of the batch reached the file, so the retry does not write those lines twice.
                // If even that fails, the retry can duplicate them: delivery is at least once.
                try { stream.SetLength(start); }
                catch (Exception truncation) when (truncation is IOException or UnauthorizedAccessException) { _logger?.LogWarning(truncation, "A partly written audit batch could not be removed before its retry."); }
                throw;
            }
        }
        return true;
    }

    /// <summary>Windows files take over the permissions of the directory.</summary>
    private static void MakePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void RotateIfNeeded(AuditFileSet files, string active, int incoming)
    {
        FileInfo info = new(active);
        if (!info.Exists || info.Length + incoming <= _options.MaximumAuditFileBytes)
            return;
        File.Move(active, files.NextRotatedPath(_directory, _time.GetUtcNow()), overwrite: false);
        int maximum = files == AuditFileSet.SignedIn ? _options.MaximumAuditFiles : _options.MaximumUnauthenticatedAuditFiles;
        foreach (string old in files.RotatedFiles(_directory).Skip(maximum))
            File.Delete(old);
    }

    #region Removing old records

    private string TrimmedPath => Path.Combine(_directory, "trimmed.tmp");

    private void RemoveExpiredOnTimer()
    {
        if (!RemoveExpired())
            _expiry?.Change(ExpiryRetryInterval, ExpiryInterval);
    }

    /// <summary>
    /// Removes records older than <see cref="LeanCorpusSecurityOptions.AuditRetention"/>. Returns false when a file could not
    /// be changed. The others are done all the same.
    /// </summary>
    private bool RemoveExpired()
    {
        DateTimeOffset oldest = _time.GetUtcNow() - _options.AuditRetention;
        bool complete = true;
        foreach (AuditFileSet files in AuditFileSet.All)
        {
            lock (_fileGate)
            {
                string[] rotatedFiles = [];
                complete &= TryRemove(() => rotatedFiles = files.RotatedFiles(_directory));
                foreach (string rotated in rotatedFiles)
                    complete &= TryRemove(() => RemoveExpired(rotated, oldest, files.RotatedAt(rotated) < oldest));
                complete &= TryRemove(() => RemoveExpired(files.ActivePath(_directory), oldest, isExpired: false));
            }
        }
        return complete;
    }

    private bool TryRemove(Action remove)
    {
        try
        {
            remove();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(exception, "Audit records older than {Retention} could not all be removed; this is tried again.", _options.AuditRetention);
            return false;
        }
    }

    /// <summary>
    /// Deletes a file that holds only expired records. Another one is written again without them: they are at its start.
    /// </summary>
    private void RemoveExpired(string path, DateTimeOffset oldest, bool isExpired)
    {
        File.Delete(TrimmedPath);
        if (isExpired)
        {
            File.Delete(path);
            return;
        }

        long length;
        using (FileStream? source = AuditLineReader.TryOpen(path))
        {
            if (source is null)
                return;
            long start = AuditLineReader.FindFirstKept(source, oldest);
            if (start == 0)
                return;
            length = source.Length - start;
            source.Position = start;
            using FileStream kept = new(TrimmedPath, FileMode.Create, FileAccess.Write, FileShare.None);
            MakePrivate(TrimmedPath);
            source.CopyTo(kept);
            kept.Flush(flushToDisk: true);
        }
        if (length > 0)
        {
            File.Move(TrimmedPath, path, overwrite: true);
            return;
        }
        File.Delete(path);
        File.Delete(TrimmedPath);
    }

    #endregion

    /// <summary>A record, and the files it belongs in.</summary>
    private readonly record struct Entry(AuditRecord Record, AuditFileSet Files);
}

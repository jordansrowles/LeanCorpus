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

/// <summary>Writes audit events as JSON lines under the system root, rotating by size.</summary>
/// <remarks>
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
    internal const string ActiveFileName = "audit.jsonl";
    internal const string CorrelationHeader = "X-Correlation-ID";
    private const int MaximumNameLength = 256;
    private const int MaximumDetailLength = 1024;
    private readonly LeanCorpusSecurityOptions _options;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ILogger<JsonlAuditPublisher>? _logger;
    private readonly TimeProvider _time;
    private readonly Channel<AuditRecord> _queue = Channel.CreateBounded<AuditRecord>(new BoundedChannelOptions(4096)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private static readonly System.Diagnostics.Metrics.Meter Meter = new(Diagnostics.SecurityTelemetryIdentity.MeterName, Diagnostics.SecurityTelemetryIdentity.Version);
    private static readonly System.Diagnostics.Metrics.Counter<long> LostCounter = Meter.CreateCounter<long>("leancorpus.server.audit.lost", "{record}", "Audit records lost.");
    private static readonly System.Diagnostics.Metrics.Counter<long> WriteFailureCounter = Meter.CreateCounter<long>("leancorpus.server.audit.write_failures", "{failure}", "Failed audit writes.");
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(5);
    private readonly string _directory;
    private readonly Lock _statusGate = new();
    private AuditWriterStatus _status = new(0, 0, null, null);
    private Task? _writer;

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
        await EnqueueAsync(CreateRecord(auditEvent.Context, auditEvent.IsSuccessful, auditEvent.FailureCode, null), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records a security event that does not pass through the server core, such as a sign-in.</summary>
    public ValueTask PublishSecurityEventAsync(OperationKind operation, CallerIdentity caller, bool succeeded, string? failureCode, string? detail, CancellationToken cancellationToken = default)
    {
        OperationContext context = new(Guid.NewGuid().ToString("N"), operation, caller, _time.GetUtcNow());
        return EnqueueAsync(CreateRecord(context, succeeded, failureCode, detail), cancellationToken);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _writer ??= Task.Run(WriteLoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        if (_writer is not null)
            await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        if (_writer is not null)
            await _writer.ConfigureAwait(false);
    }

    private async ValueTask EnqueueAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        if (_writer is null)
        {
            // Not hosted (for example a unit test or an embedded host without hosted services): write inline.
            WriteInline(record);
            return;
        }
        if (!_queue.Writer.TryWrite(record))
        {
            try
            {
                await _queue.Writer.WriteAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                WriteInline(record);
            }
        }
    }

    /// <summary>
    /// Writes one record on the caller's thread. With no writer to retry it, a failed write loses the record, which is
    /// counted and reported; the request still never fails because of the audit log.
    /// </summary>
    private void WriteInline(AuditRecord record)
    {
        try
        {
            WriteBatch([record]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            WriteFailureCounter.Add(1);
            _logger?.LogError(exception, "An audit record could not be written and there is no writer to retry it.");
            Lose(1);
            UpdateStatus(status => status with { LastFailureUtc = _time.GetUtcNow(), LastFailure = exception.Message });
        }
    }

    private AuditRecord CreateRecord(OperationContext context, bool succeeded, string? failureCode, string? detail)
    {
        // A host-verified in-process caller describes the action; the request context, if any, belongs to its connection.
        InvocationCaller? invocation = InvocationCallerScope.Current;
        HttpContext? http = invocation is null ? _httpContextAccessor?.HttpContext : null;
        string? correlation = context.CorrelationId
            ?? invocation?.CorrelationId
            ?? http?.Request.Headers[CorrelationHeader].FirstOrDefault()
            ?? Activity.Current?.TraceId.ToString();
        return new AuditRecord(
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
        or OperationKind.ReadOperations or OperationKind.ReadTelemetry;

    private async Task WriteLoopAsync()
    {
        List<AuditRecord> pending = new(256);
        ChannelReader<AuditRecord> reader = _queue.Reader;
        TimeSpan retryDelay = TimeSpan.Zero;
        while (true)
        {
            if (pending.Count == 0 && !await reader.WaitToReadAsync().ConfigureAwait(false))
                return;
            // While writes fail the queue keeps draining into the spool, so callers are never held up by the disk.
            int limit = retryDelay == TimeSpan.Zero ? 256 : int.MaxValue;
            while (pending.Count < limit && reader.TryRead(out AuditRecord? record))
                pending.Add(record);
            Spool(pending);
            try
            {
                WriteBatch(pending);
                pending.Clear();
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

    /// <summary>Drops the oldest records beyond the spool limit, counting them as lost.</summary>
    private void Spool(List<AuditRecord> pending)
    {
        int excess = pending.Count - _options.MaximumPendingAuditRecords;
        if (excess <= 0)
            return;
        pending.RemoveRange(0, excess);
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

    private void WriteBatch(IReadOnlyList<AuditRecord> records)
    {
        StringBuilder lines = new();
        foreach (AuditRecord record in records)
            lines.Append(JsonSerializer.Serialize(record, AuditJsonContext.Default.AuditRecord)).Append('\n');
        byte[] bytes = Encoding.UTF8.GetBytes(lines.ToString());
        lock (_fileGate)
        {
            string active = Path.Combine(_directory, ActiveFileName);
            RotateIfNeeded(active, bytes.Length);
            using FileStream stream = new(active, FileMode.Append, FileAccess.Write, FileShare.Read);
            long start = stream.Position;
            if (!OperatingSystem.IsWindows() && start == 0)
                File.SetUnixFileMode(active, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
    }

    private void RotateIfNeeded(string active, int incoming)
    {
        FileInfo info = new(active);
        if (!info.Exists || info.Length + incoming <= _options.MaximumAuditFileBytes)
            return;
        string stamp = _time.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        File.Move(active, Path.Combine(_directory, $"audit-{stamp}.jsonl"), overwrite: false);
        foreach (string old in RotatedFiles(_directory).Skip(_options.MaximumAuditFiles))
            File.Delete(old);
    }

    internal static IEnumerable<string> RotatedFiles(string directory) =>
        Directory.EnumerateFiles(directory, "audit-*.jsonl").OrderByDescending(static path => path, StringComparer.Ordinal);
}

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
using Rowles.LeanCorpus.Server.Security.Serialisation;

namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Writes audit events as JSON lines under the system root, rotating by size.</summary>
/// <remarks>Events are queued and written by a background loop so that audit I/O does not sit on the request path.
/// The queue is bounded and applies back-pressure rather than dropping events.</remarks>
public sealed class JsonlAuditPublisher : IAuditPublisher, IHostedService, IAsyncDisposable
{
    internal const string ActiveFileName = "audit.jsonl";
    internal const string CorrelationHeader = "X-Correlation-ID";
    private readonly LeanCorpusSecurityOptions _options;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ILogger<JsonlAuditPublisher>? _logger;
    private readonly TimeProvider _time;
    private readonly Channel<AuditRecord> _queue = Channel.CreateBounded<AuditRecord>(new BoundedChannelOptions(4096)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private readonly string _directory;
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
            WriteBatch([record]);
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
                WriteBatch([record]);
            }
        }
    }

    private AuditRecord CreateRecord(OperationContext context, bool succeeded, string? failureCode, string? detail)
    {
        HttpContext? http = _httpContextAccessor?.HttpContext;
        string? correlation = context.CorrelationId
            ?? http?.Request.Headers[CorrelationHeader].FirstOrDefault()
            ?? Activity.Current?.TraceId.ToString();
        if (correlation is { Length: > 128 })
            correlation = correlation[..128];
        return new AuditRecord(
            _time.GetUtcNow(),
            context.RequestId,
            correlation,
            context.Operation.ToString(),
            context.IndexName,
            context.Caller.SubjectId,
            context.Caller.AuthenticationScheme,
            context.Caller.Roles,
            Transport(http),
            http?.Connection.RemoteIpAddress?.ToString(),
            succeeded,
            failureCode,
            detail);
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
        or OperationKind.ReadOperations;

    private async Task WriteLoopAsync()
    {
        List<AuditRecord> batch = new(256);
        ChannelReader<AuditRecord> reader = _queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (batch.Count < 256 && reader.TryRead(out AuditRecord? record))
                batch.Add(record);
            try
            {
                WriteBatch(batch);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger?.LogError(exception, "Writing {Count} audit records failed.", batch.Count);
            }
            batch.Clear();
        }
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
            if (!OperatingSystem.IsWindows() && stream.Position == 0)
                File.SetUnixFileMode(active, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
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

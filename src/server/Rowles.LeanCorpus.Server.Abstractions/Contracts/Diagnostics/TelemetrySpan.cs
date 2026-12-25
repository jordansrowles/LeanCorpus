namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>
/// A summary of one finished span. It never holds query text, document identifiers or field values: only the span's
/// name, timing, status and the index it ran against.
/// </summary>
/// <param name="Source">The activity source that started the span.</param>
/// <param name="Name">The span name.</param>
/// <param name="StartUtc">When the span started.</param>
/// <param name="DurationMilliseconds">How long the span took.</param>
/// <param name="Status">The span status: <c>unset</c>, <c>ok</c> or <c>error</c>.</param>
/// <param name="IndexName">The index the span ran against, when it names one.</param>
/// <param name="ErrorType">The error type when the span failed.</param>
/// <param name="TraceId">The trace identifier.</param>
/// <param name="SpanId">The span identifier.</param>
/// <param name="ParentSpanId">The parent span identifier, when the span has a parent.</param>
/// <param name="SourceVersion">Producer scope version when supplied.</param>
public sealed record TelemetrySpan(
    string Source,
    string Name,
    DateTimeOffset StartUtc,
    double DurationMilliseconds,
    string Status,
    string? IndexName,
    string? ErrorType,
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string? SourceVersion = null);

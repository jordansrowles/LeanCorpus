using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Indices;

/// <summary>What the index overview shows. Parts the server could not supply carry their own failure.</summary>
/// <param name="Statistics">Document, segment and storage statistics.</param>
/// <param name="Schema">The schema and settings, when the host manages schemas.</param>
/// <param name="SchemaFailure">Why the schema is unavailable, if it is.</param>
/// <param name="Segments">Segments of the current commit, bounded by the inspection limit.</param>
/// <param name="SegmentsTruncated">Whether more segments exist than were returned.</param>
/// <param name="SegmentsFailure">Why segments are unavailable, if they are.</param>
/// <param name="ReaderState">The reader state, as reported by inspection.</param>
/// <param name="Health">The index's health, when the server reports per-index health.</param>
public sealed record IndexOverview(
    IndexStatisticsResponse Statistics,
    IndexSchemaResponse? Schema,
    ApiFailure? SchemaFailure,
    IReadOnlyList<SegmentSummary> Segments,
    bool SegmentsTruncated,
    ApiFailure? SegmentsFailure,
    JsonElement? ReaderState,
    IndexHealthSummary? Health);

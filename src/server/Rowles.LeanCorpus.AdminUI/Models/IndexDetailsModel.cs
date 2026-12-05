using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>Index details view model.</summary>
public sealed record IndexDetailsModel(
    string Name,
    IndexStatisticsResponse? Statistics,
    IReadOnlyList<IndexFieldDefinition> Fields,
    IReadOnlyList<SegmentRow> Segments,
    ReaderStateRow? Reader,
    IndexHealthSummary? Health,
    string? Error,
    AdminCapabilities Capabilities,
    Func<string, string> ActionUrl,
    OperationOutcome? LastOutcome = null);

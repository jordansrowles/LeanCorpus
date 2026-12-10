namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Requests a terms, range or date-histogram facet. <c>Interval</c> applies to date histograms: minute, hour, day, week, month, quarter, year, or a fixed width such as 15m, 6h or 2d.</summary>
public sealed record FacetDefinition(string Name, string Field, FacetKind Kind, int? Size = null, IReadOnlyList<FacetRange>? Ranges = null, string? Interval = null);

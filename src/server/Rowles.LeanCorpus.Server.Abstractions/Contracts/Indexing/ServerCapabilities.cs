using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Describes what this server accepts, so that clients and the Admin UI can build valid requests.</summary>
/// <param name="FieldTypes">Supported field types.</param>
/// <param name="QueryKinds">Supported query kinds.</param>
/// <param name="FacetKinds">Supported facet kinds.</param>
/// <param name="Analysers">The analysers a schema can name: the built-in ones and those the host registered.</param>
/// <param name="Tokenisers">Tokenisers a schema analysis chain can use.</param>
/// <param name="CharacterFilters">Character filters a schema analysis chain can use.</param>
/// <param name="TokenFilters">Token filters a schema analysis chain can use.</param>
/// <param name="Normalisers">Built-in keyword normaliser names.</param>
/// <param name="Similarities">Per-field similarity names.</param>
/// <param name="DateFormats">Named date formats; any other value is treated as a custom .NET format string.</param>
/// <param name="Limits">Configured request budgets, by option name.</param>
/// <param name="AggregationKinds">The aggregation metrics a search may request.</param>
public sealed record ServerCapabilities(
    IReadOnlyList<IndexFieldType> FieldTypes,
    IReadOnlyList<QueryKind> QueryKinds,
    IReadOnlyList<FacetKind> FacetKinds,
    IReadOnlyList<string> Analysers,
    IReadOnlyList<string> Tokenisers,
    IReadOnlyList<string> CharacterFilters,
    IReadOnlyList<string> TokenFilters,
    IReadOnlyList<string> Normalisers,
    IReadOnlyList<string> Similarities,
    IReadOnlyList<string> DateFormats,
    IReadOnlyDictionary<string, long> Limits,
    IReadOnlyList<AggregationKind>? AggregationKinds = null);

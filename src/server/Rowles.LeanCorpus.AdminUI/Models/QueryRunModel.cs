using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>Result of a query console run.</summary>
public sealed record QueryRunModel(SearchResponse? Response, ExplainResponse? Explanation, string? Error);

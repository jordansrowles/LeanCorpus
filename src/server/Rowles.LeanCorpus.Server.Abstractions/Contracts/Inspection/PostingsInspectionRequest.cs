namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>Lists the live documents that contain one term.</summary>
/// <param name="Field">A text, keyword or boolean field, or <c>_id</c>.</param>
/// <param name="Term">The indexed (analysed) term.</param>
/// <param name="AfterDocument">Only postings after this internal document number; the previous page's cursor.</param>
/// <param name="Limit">The most postings to return.</param>
/// <param name="IncludePositions">Whether to return each posting's positions.</param>
public sealed record PostingsInspectionRequest(string Field, string Term, int? AfterDocument = null, int Limit = 100, bool IncludePositions = true);

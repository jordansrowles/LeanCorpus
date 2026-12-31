using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

/// <summary>Maps code-registered indexes, which have no server schema, onto the Admin UI's services.</summary>
public sealed class LeanCorpusIndexAdminOptions
{
    /// <summary>
    /// Gets or sets the stored field that holds each document's identifier. Hits show its value, and document lookup and
    /// explain find documents by it. Hits without the field show their internal document number.
    /// </summary>
    public string DocumentIdField { get; set; } = "id";

    /// <summary>Gets or sets the field a query string searches when it names no field, or <see langword="null"/> to require one.</summary>
    public string? DefaultSearchField { get; set; }

    /// <summary>
    /// Gets the analysers that query strings use, by field name. Other fields use a <see cref="StandardAnalyser"/>. Add
    /// the analysers the indexes are written with, and a <see cref="KeywordAnalyser"/> for fields that hold exact values.
    /// Each must be an <see cref="IThreadLocalAnalyser"/>, because searches run at the same time.
    /// </summary>
    public IDictionary<string, IAnalyser> FieldAnalysers { get; } = new Dictionary<string, IAnalyser>(StringComparer.Ordinal);

    /// <summary>Gets or sets the most hits one search returns.</summary>
    public int MaximumResults { get; set; } = 100;

    /// <summary>Gets or sets the deepest nesting of boolean queries accepted.</summary>
    public int MaximumQueryDepth { get; set; } = 16;

    /// <summary>Gets or sets the most clauses one query may contain, counted across every level.</summary>
    public int MaximumQueryClauses { get; set; } = 1_024;
}

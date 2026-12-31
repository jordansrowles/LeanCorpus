using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.Search.Parsing;

/// <summary>
/// A <see cref="QueryParser"/> that refuses wildcards, prefixes and text ranges which the analyser of the field cannot
/// prepare. <see cref="QueryParser"/> uses such text as typed, and then usually finds nothing.
/// </summary>
public sealed class AnalysingQueryParser : QueryParser
{
    /// <summary>Initialises an analysing query parser.</summary>
    /// <param name="defaultField">The field used when no explicit field prefix is present.</param>
    /// <param name="analyser">The analyser used to normalise literal query text.</param>
    /// <param name="lenient">Must be <see langword="false"/>; lenient recovery was removed.</param>
    /// <exception cref="NotSupportedException">Thrown when <paramref name="lenient"/> is <see langword="true"/>.</exception>
    public AnalysingQueryParser(string defaultField, IAnalyser analyser, bool lenient = false)
        : base(defaultField, analyser, lenient)
    {
    }

    /// <summary>Initialises an analysing query parser with explicit parser-time budgets.</summary>
    /// <param name="defaultField">The field used when no explicit field prefix is present.</param>
    /// <param name="analyser">The analyser used to normalise literal query text.</param>
    /// <param name="options">The parser-time limits to enforce for each query.</param>
    public AnalysingQueryParser(string defaultField, IAnalyser analyser, QueryParserOptions options)
        : base(defaultField, analyser, options)
    {
    }

    /// <summary>Initialises an analysing parser with a per-parse analyser factory.</summary>
    /// <param name="defaultField">The field used when no explicit field prefix is present.</param>
    /// <param name="analyserFactory">Creates an analyser for each parse invocation.</param>
    /// <param name="lenient">Must be <see langword="false"/>; lenient recovery was removed.</param>
    /// <exception cref="NotSupportedException">Thrown when <paramref name="lenient"/> is <see langword="true"/>.</exception>
    public AnalysingQueryParser(string defaultField, Func<IAnalyser> analyserFactory, bool lenient = false)
        : base(defaultField, analyserFactory, lenient)
    {
    }

    /// <summary>Initialises an analysing parser with explicit budgets and a per-parse analyser factory.</summary>
    /// <param name="defaultField">The field used when no explicit field prefix is present.</param>
    /// <param name="analyserFactory">Creates an analyser for each parse invocation.</param>
    /// <param name="options">The parser-time limits to enforce for each query.</param>
    public AnalysingQueryParser(string defaultField, Func<IAnalyser> analyserFactory, QueryParserOptions options)
        : base(defaultField, analyserFactory, options)
    {
    }

    /// <inheritdoc/>
    /// <exception cref="QueryParseException">The analyser cannot prepare part of the term as one word.</exception>
    protected override string AnalyseMultiTerm(string field, string term) =>
        NormaliseMultiTermPattern(term, literal => NormaliseSingleTerm(AnalyserOf(field), literal));

    /// <inheritdoc/>
    /// <exception cref="QueryParseException">The analyser cannot prepare the text as one word.</exception>
    protected override string AnalyseRangeBound(string field, string term) => NormaliseSingleTerm(AnalyserOf(field), term);
}

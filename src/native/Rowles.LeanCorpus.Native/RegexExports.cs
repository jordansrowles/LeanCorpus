using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

/// <summary>
/// Options for regular expressions, with the values of <see cref="RegexOptions"/>. .NET adds options to its enum in
/// new versions, so this one keeps the C API the same whichever version builds it. Compiled is left out because
/// Native AOT cannot use it.
/// </summary>
[Flags]
public enum RegexFlags
{
    None = 0,
    IgnoreCase = RegexOptions.IgnoreCase,
    Multiline = RegexOptions.Multiline,
    ExplicitCapture = RegexOptions.ExplicitCapture,
    Singleline = RegexOptions.Singleline,
    IgnorePatternWhitespace = RegexOptions.IgnorePatternWhitespace,
    RightToLeft = RegexOptions.RightToLeft,
    EcmaScript = RegexOptions.ECMAScript,
    CultureInvariant = RegexOptions.CultureInvariant,
    NonBacktracking = RegexOptions.NonBacktracking
}

internal static class RegexExports
{
    /// <summary>Matches whole terms. maximum_expansions limits how many different terms can match, and null removes the limit.</summary>
    [NativeExport("lc_regexp_query_new", Replaces = "Rowles.LeanCorpus.Search.Queries.RegexpQuery..ctor")]
    public static RegexpQuery Query(string field, string pattern, RegexFlags options, int? maximumExpansions) =>
        new(field, pattern, (RegexOptions)options, maximumExpansions);

    /// <summary>Makes a token of each match.</summary>
    [NativeExport("lc_pattern_tokeniser_new", Replaces = "Rowles.LeanCorpus.Analysis.Tokenisers.PatternTokeniser..ctor")]
    public static PatternTokeniser Tokeniser(string pattern, RegexFlags options) => new(pattern, (RegexOptions)options);

    /// <summary>Replaces each match in a token. The replacement can use groups, such as $1.</summary>
    [NativeExport("lc_pattern_replace_filter_new", Replaces = "Rowles.LeanCorpus.Analysis.Filters.PatternReplaceFilter..ctor")]
    public static PatternReplaceFilter Filter(string pattern, string replacement, RegexFlags options) => new(pattern, replacement, (RegexOptions)options);
}

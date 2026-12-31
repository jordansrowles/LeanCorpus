using System.Collections.Frozen;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.Core.Analysis;

/// <summary>
/// Code-owned registry of the analysis components a custom <see cref="AnalysisDefinition"/> may name (ADR-S002, D5).
/// Names are fixed contract values: renaming or removing one changes existing schemas, so components are only added.
/// Components take no parameters; parameterised components need a contract change first.
/// </summary>
internal static class AnalysisComponentRegistry
{
    private static readonly FrozenDictionary<string, Func<ISpanTokeniser>> Tokenisers = new Dictionary<string, Func<ISpanTokeniser>>(StringComparer.Ordinal)
    {
        ["standard"] = static () => new Tokeniser(),
        ["whitespace"] = static () => new WhitespaceTokeniser(),
        ["letter"] = static () => new LetterTokeniser(),
        ["keyword"] = static () => new KeywordTokeniser(),
        ["url_email"] = static () => new UrlEmailTokeniser(),
        ["cjk_bigram"] = static () => new CJKBigramTokeniser(),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, Func<ISpanTokenFilter>> TokenFilters = new Dictionary<string, Func<ISpanTokenFilter>>(StringComparer.Ordinal)
    {
        ["lowercase"] = static () => new LowercaseFilter(),
        ["accent_folding"] = static () => new TextFoldingFilter(TextFolding.AccentsOnly),
        ["text_folding"] = static () => new TextFoldingFilter(),
        ["stop"] = static () => new StopWordFilter(),
        ["porter_stem"] = static () => new PorterStemmerFilter(),
        ["unique"] = static () => new UniqueTokenFilter(),
        ["reverse"] = static () => new ReverseStringFilter(),
        ["decimal_digit"] = static () => new DecimalDigitFilter(),
        ["classic"] = static () => new ClassicFilter(),
        ["elision"] = static () => new ElisionFilter(),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, Func<ICharFilter>> CharacterFilters = new Dictionary<string, Func<ICharFilter>>(StringComparer.Ordinal)
    {
        ["html_strip"] = static () => new HtmlStripCharFilter(),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Registered tokeniser names.</summary>
    internal static IEnumerable<string> TokeniserNames => Tokenisers.Keys;

    /// <summary>Registered token filter names.</summary>
    internal static IEnumerable<string> TokenFilterNames => TokenFilters.Keys;

    /// <summary>Registered character filter names.</summary>
    internal static IEnumerable<string> CharacterFilterNames => CharacterFilters.Keys;

    /// <summary>Returns the first problem with <paramref name="definition"/>, or <see langword="null"/> when every component is registered.</summary>
    internal static string? Validate(string name, AnalysisDefinition definition)
    {
        if (!Tokenisers.ContainsKey(definition.Tokeniser))
            return $"Analysis '{name}' names unknown tokeniser '{definition.Tokeniser}'. Known tokenisers: {string.Join(", ", Tokenisers.Keys.Order(StringComparer.Ordinal))}.";
        foreach (string filter in definition.CharacterFilters ?? [])
        {
            if (!CharacterFilters.ContainsKey(filter))
                return $"Analysis '{name}' names unknown character filter '{filter}'. Known character filters: {string.Join(", ", CharacterFilters.Keys.Order(StringComparer.Ordinal))}.";
        }
        foreach (string filter in definition.TokenFilters ?? [])
        {
            if (!TokenFilters.ContainsKey(filter))
                return $"Analysis '{name}' names unknown token filter '{filter}'. Known token filters: {string.Join(", ", TokenFilters.Keys.Order(StringComparer.Ordinal))}.";
        }
        return null;
    }

    /// <summary>Builds the analyser described by a validated definition.</summary>
    internal static IAnalyser Create(string name, AnalysisDefinition definition)
    {
        if (Validate(name, definition) is { } problem)
            throw new ArgumentException(problem, nameof(definition));
        ICharFilter[] characterFilters = (definition.CharacterFilters ?? []).Select(filter => CharacterFilters[filter]()).ToArray();
        Analyser chain = new(Tokenisers[definition.Tokeniser](), (definition.TokenFilters ?? []).Select(filter => TokenFilters[filter]()).ToArray());
        return characterFilters.Length == 0 ? chain : new CharacterFilteringAnalyser(characterFilters, chain);
    }

    /// <summary>Applies character filters before the token chain and maps token offsets back to the original text.</summary>
    private sealed class CharacterFilteringAnalyser(ICharFilter[] filters, IAnalyser inner) : IThreadLocalAnalyser
    {
        public IAnalyser CreateThreadLocalAnalyser() =>
            new CharacterFilteringAnalyser(filters, inner is IThreadLocalAnalyser threadLocal ? threadLocal.CreateThreadLocalAnalyser() : inner);

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            CharFilterResult filtered = new(input.ToString());
            foreach (ICharFilter filter in filters)
                filtered = filtered.Apply(filter);
            if (filtered.OffsetCorrections.IsIdentity)
            {
                inner.Analyse(filtered.Text.AsSpan(), sink);
                return;
            }
            inner.Analyse(filtered.Text.AsSpan(), new CorrectingSink(sink, filtered.OffsetCorrections));
        }
    }

    private sealed class CorrectingSink(ISpanTokenSink inner, OffsetCorrectionMap map) : ISpanTokenSink
    {
        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null) =>
            inner.Add(text, map.CorrectStartOffset(startOffset), map.CorrectEndOffset(endOffset), type, positionIncrement, payload);

        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, int positionLength, byte[]? payload) =>
            inner.Add(text, map.CorrectStartOffset(startOffset), map.CorrectEndOffset(endOffset), type, positionIncrement, positionLength, payload);
    }
}

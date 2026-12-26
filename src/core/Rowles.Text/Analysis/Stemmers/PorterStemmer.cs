using Rowles.LeanCorpus.Analysis.Filters;

namespace Rowles.LeanCorpus.Analysis.Stemmers;

/// <summary>Adapter that exposes Porter stemming through <see cref="ISpanStemmer"/>.</summary>
public sealed class PorterStemmer : IShareableSpanStemmer
{
    /// <inheritdoc/>
    public int Stem(ReadOnlySpan<char> word, Span<char> output) =>
        output.Length < word.Length ? -1 : PorterStemmerFilter.Stem(word, output);

    /// <summary>Convenience overload returning a stemmed string.</summary>
    public string Stem(string word) => PorterStemmerFilter.Stem(word);
}

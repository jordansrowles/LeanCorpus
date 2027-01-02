using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Stemmers.Snowball;

namespace Rowles.LeanCorpus.Analysis.Stemmers;

/// <summary>
/// Spanish stemmer implementing the official Snowball 3.2.0 <c>spanish</c> algorithm
/// (<see href="https://snowballstem.org/algorithms/spanish/stemmer.html"/>). Removes attached pronouns, standard and verb suffixes within the Snowball regions, and normalises acute accents in the result.
/// </summary>
/// <remarks>
/// <para>Expects lower-cased input, as <see cref="Filters.LowercaseFilter"/> produces; the language
/// analysers lower-case before stemming. Output matches the official Snowball word list exactly.</para>
/// <para>Holds no mutable state and is safe to share between threads.</para>
/// </remarks>
public sealed class SpanishStemmer : SnowballStemmer, ITermNormaliser
{
    /// <inheritdoc/>
    /// <remarks>Not used: this stemmer runs the Snowball algorithm rather than suffix tables.</remarks>
    protected override (string Suffix, string Replacement)[][] Steps => NoSteps;

    /// <inheritdoc/>
    public override string Stem(string word) => SnowballPort.Stem(SnowballAlgorithm.Spanish, word);

    /// <inheritdoc/>
    public override int Stem(ReadOnlySpan<char> word, Span<char> output)
        => SnowballPort.Stem(SnowballAlgorithm.Spanish, word, output);

    /// <summary>Changes the letters of lower-cased text as <see cref="Stem(ReadOnlySpan{char}, Span{char})"/> does, and keeps its ending.</summary>
    bool ITermNormaliser.TryNormalise(ReadOnlySpan<char> input, out string normalised)
    {
        normalised = StemmerLetters.Spanish(input);
        return normalised.Length > 0;
    }
}

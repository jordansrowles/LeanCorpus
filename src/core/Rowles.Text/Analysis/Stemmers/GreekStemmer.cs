using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Stemmers.Snowball;

namespace Rowles.LeanCorpus.Analysis.Stemmers;

/// <summary>
/// Greek stemmer implementing the official Snowball 3.2.0 <c>greek</c> algorithm
/// (<see href="https://snowballstem.org/algorithms/greek/stemmer.html"/>) for Modern Greek. Removes accents, treats
/// <c>ς</c> as <c>σ</c>, and then removes noun, adjective and verb endings.
/// </summary>
/// <remarks>
/// <para>Output matches the official Snowball word list exactly, so a few words have an empty stem (<c>ίδιο</c>).
/// <see cref="Filters.StemTokenFilter"/> keeps such a word as it is. Some related forms get different stems, such as
/// <c>βιβλίο</c> and <c>βιβλία</c>.</para>
/// <para>The algorithm knows the accents of modern spelling only. Fold the text first with
/// <see cref="Filters.TextFoldingFilter"/>, as the <c>el</c> analyser does, to match older spelling too.</para>
/// <para>Holds no mutable state and is safe to share between threads.</para>
/// </remarks>
public sealed class GreekStemmer : SnowballStemmer, ITermNormaliser
{
    /// <inheritdoc/>
    /// <remarks>Not used: this stemmer runs the Snowball algorithm rather than suffix tables.</remarks>
    protected override (string Suffix, string Replacement)[][] Steps => NoSteps;

    /// <inheritdoc/>
    public override string Stem(string word) => SnowballPort.Stem(SnowballAlgorithm.Greek, word);

    /// <inheritdoc/>
    public override int Stem(ReadOnlySpan<char> word, Span<char> output)
        => SnowballPort.Stem(SnowballAlgorithm.Greek, word, output);

    /// <summary>Changes the letters of lower-cased text as <see cref="Stem(ReadOnlySpan{char}, Span{char})"/> does, and keeps its ending.</summary>
    bool ITermNormaliser.TryNormalise(ReadOnlySpan<char> input, out string normalised)
    {
        normalised = StemmerLetters.Greek(input);
        return normalised.Length > 0;
    }
}

using System.Text;

namespace Rowles.LeanCorpus.Search.Queries;

/// <summary>
/// Matches terms within a Levenshtein edit distance of the target term. An edit adds, removes or changes one letter, and
/// a letter is a Unicode character (a scalar value), in every language.
/// </summary>
public sealed class FuzzyQuery : Query
{
    /// <summary>Default maximum number of matching terms to expand.</summary>
    public const int DefaultMaxExpansions = 64;

    /// <inheritdoc/>
    public override string Field { get; }

    /// <summary>Gets the target term that candidate terms are compared against.</summary>
    public string Term { get; }

    /// <summary>Gets the maximum number of Levenshtein edits allowed for a term to match.</summary>
    public int MaxEdits { get; }

    /// <summary>
    /// Maximum number of matching terms to expand into the scored query.
    /// The limit is applied to distinct terms across the complete searcher. The closest
    /// terms by edit distance are kept, with UTF-8 term-byte order breaking equal-distance ties.
    /// </summary>
    public int MaxExpansions { get; }

    /// <summary>
    /// Initialises a new <see cref="FuzzyQuery"/> for the given field and term. Without a number of edits, the length of the
    /// term decides: see <see cref="DefaultMaxEdits"/>.
    /// </summary>
    /// <param name="field">The field to search.</param>
    /// <param name="term">The target term to fuzzily match against.</param>
    /// <param name="maxEdits">Maximum Levenshtein edit distance (0–2), or <see langword="null"/> for the number that suits the term.</param>
    /// <param name="maxExpansions">Maximum number of expanded terms to score. Default: <see cref="DefaultMaxExpansions"/>.</param>
    public FuzzyQuery(string field, string term, int? maxEdits = null, int maxExpansions = DefaultMaxExpansions)
        : this(field, term, maxEdits ?? DefaultMaxEdits(term), maxExpansions) { }

    /// <summary>Initialises a new <see cref="FuzzyQuery"/> for the given field and term, with a number of edits.</summary>
    /// <param name="field">The field to search.</param>
    /// <param name="term">The target term to fuzzily match against.</param>
    /// <param name="maxEdits">Maximum Levenshtein edit distance (0–2), for a term of any length.</param>
    /// <param name="maxExpansions">Maximum number of expanded terms to score. Default: <see cref="DefaultMaxExpansions"/>.</param>
    public FuzzyQuery(string field, string term, int maxEdits, int maxExpansions = DefaultMaxExpansions)
    {
        if (maxEdits is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(maxEdits), maxEdits, "Maximum edit distance must be between 0 and 2.");
        ArgumentOutOfRangeException.ThrowIfLessThan(maxExpansions, 1);

        Field = field;
        Term = term;
        MaxEdits = maxEdits;
        MaxExpansions = maxExpansions;
    }

    /// <summary>
    /// Returns the edits that suit the length of a term: none for one or two letters, one for three to five, and two for
    /// longer terms. In a short word, one other letter usually makes a different word.
    /// </summary>
    /// <param name="term">The target term.</param>
    public static int DefaultMaxEdits(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        int letters = 0;
        foreach (Rune _ in term.EnumerateRunes())
        {
            if (++letters > 5)
                return 2;
        }

        return letters < 3 ? 0 : 1;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) =>
        obj is FuzzyQuery other &&
        string.Equals(Field, other.Field, StringComparison.Ordinal) &&
        string.Equals(Term, other.Term, StringComparison.Ordinal) &&
        MaxEdits == other.MaxEdits && MaxExpansions == other.MaxExpansions && Boost == other.Boost;

    /// <inheritdoc/>
    public override int GetHashCode() => CombineBoost(HashCode.Combine(nameof(FuzzyQuery), Field, Term, MaxEdits, MaxExpansions));
}

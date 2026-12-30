using System.Collections.Frozen;
using System.Text;
using Rowles.LeanCorpus.Analysis.Folding;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Turns letters into the plain letters that people type instead, so that <c>café</c> and <c>cafe</c>, or
/// <c>λόγος</c> and <c>λογοσ</c>, are the same word. Use the same folding when indexing and when searching:
/// <see cref="TextFoldingFilter"/> does that in an analyser.
/// </summary>
/// <remarks>
/// The rules come from Unicode 17 and are part of this library, so the result is the same on every system.
/// Folding does not change capitals. Instances cannot change, and any number of threads can use one.
/// </remarks>
public sealed class TextFolding
{
    private const string CyrillicShortI = "йЙ";

    private readonly FrozenSet<int> _kept;
    private readonly bool _accentsOnly;
    private readonly bool _isGerman;
    private readonly Lazy<FoldingTable> _table;

    private TextFolding(string name, string version, string kept, bool accentsOnly = false, bool isGerman = false)
        : this(kept.EnumerateRunes().Select(static letter => letter.Value).ToFrozenSet(), accentsOnly, isGerman)
        => Identity = $"rowles-folding/{name}/{version}";

    private TextFolding(FrozenSet<int> kept, bool accentsOnly, bool isGerman)
    {
        _kept = kept;
        _accentsOnly = accentsOnly;
        _isGerman = isGerman;
        _table = new Lazy<FoldingTable>(() => new FoldingTable(new FoldingRules(_accentsOnly, _kept)));
    }

    /// <summary>
    /// For most languages. Removes accents from Latin, Greek and Cyrillic letters, and vowel marks from Arabic and
    /// Hebrew. Writes letters such as <c>ß</c>, <c>æ</c>, <c>ø</c> and <c>ł</c> as plain letters, <c>ς</c> as
    /// <c>σ</c>, joined letters such as <c>ﬁ</c> as separate letters, and full-width letters as normal ones.
    /// Keeps <c>й</c>, and the marks of all other scripts, where they make another word.
    /// </summary>
    public static TextFolding General { get; } = new("general", "1.0.0", CyrillicShortI);

    /// <summary>
    /// Removes every non-spacing mark in every script, and changes nothing else. Gives the terms of
    /// the <c>AccentFoldingFilter</c> of LeanCorpus 4, for an index that was built with it. It makes different words equal in
    /// scripts such as Hindi, Thai and Japanese, so choose <see cref="General"/> for a new index.
    /// </summary>
    public static TextFolding AccentsOnly { get; } = new("accents-only", "1.0.0", string.Empty, accentsOnly: true);

    /// <summary>
    /// <see cref="General"/>, and <c>ae</c>, <c>oe</c> and <c>ue</c> become <c>a</c>, <c>o</c> and <c>u</c> as well,
    /// so that <c>Müller</c>, <c>Mueller</c> and <c>Muller</c> are the same word. <c>ue</c> stays after a vowel or
    /// <c>q</c>, as in <c>neue</c>. Fold a text once only: a second time can remove another <c>e</c>.
    /// </summary>
    public static TextFolding German { get; } = new("german", "1.0.0", CyrillicShortI, isGerman: true);

    /// <summary><see cref="General"/>, but keeps <c>ñ</c>.</summary>
    public static TextFolding Spanish { get; } = new("spanish", "1.0.0", CyrillicShortI + "ñÑ");

    /// <summary><see cref="General"/>, but keeps <c>å</c>, <c>ä</c> and <c>ö</c>.</summary>
    public static TextFolding SwedishAndFinnish { get; } = new("swedish-finnish", "1.0.0", CyrillicShortI + "åäöÅÄÖ");

    /// <summary><see cref="General"/>, but keeps <c>æ</c>, <c>ø</c> and <c>å</c>.</summary>
    public static TextFolding DanishAndNorwegian { get; } = new("danish-norwegian", "1.0.0", CyrillicShortI + "æøåÆØÅ");

    /// <summary>
    /// The name and version of a built-in folding, such as <c>rowles-folding/general/1.0.0</c>, or null for one made
    /// with <see cref="Keep"/>. The version changes whenever the folding gives another result for any text, and an
    /// index built with the earlier version then has to be rebuilt.
    /// </summary>
    public string? Identity { get; }

    /// <summary>
    /// Makes a folding with the same rules that leaves some letters as they are. Name each letter in one case only
    /// or in both: capitals and small letters are kept together.
    /// </summary>
    /// <param name="letters">The letters to keep, such as <c>"şğ"</c>.</param>
    /// <exception cref="ArgumentException">The text holds something else than letters, or half of a surrogate pair.</exception>
    public TextFolding Keep(string letters)
    {
        ArgumentException.ThrowIfNullOrEmpty(letters);
        var characters = new List<int>();
        foreach (Rune letter in letters.EnumerateRunes())
        {
            if (letter == Rune.ReplacementChar || !(Rune.IsLetter(letter) || UnicodeFolding.IsAccent(letter.Value)))
                throw new ArgumentException($"'{letter}' (U+{letter.Value:X4}) is not a letter.", nameof(letters));
            characters.Add(letter.Value);
        }
        // A letter typed as two characters, such as s with a cedilla, is one letter here.
        UnicodeFolding.Compose(characters);

        var kept = new HashSet<int>(_kept);
        foreach (int character in characters)
        {
            if (!Rune.IsLetter(new Rune(character)))
                throw new ArgumentException($"The mark U+{character:X4} forms no letter with the one before it.", nameof(letters));
            kept.Add(character);
            kept.Add(Rune.ToLowerInvariant(new Rune(character)).Value);
            kept.Add(Rune.ToUpperInvariant(new Rune(character)).Value);
        }
        return new TextFolding(kept.ToFrozenSet(), _accentsOnly, _isGerman);
    }

    /// <summary>Folds a text. Returns the same string when there is nothing to change.</summary>
    /// <param name="text">The text to fold, of any length. Capitals stay capitals.</param>
    public string Fold(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var output = new FoldingBuffer(stackalloc char[128]);
        var shortened = new FoldingBuffer(stackalloc char[128]);
        try
        {
            return TryFold(text, ref shortened, ref output) ? output.Written.ToString() : text;
        }
        finally
        {
            shortened.Dispose();
            output.Dispose();
        }
    }

    /// <inheritdoc/>
    public override string ToString() => Identity ?? "a changed folding";

    /// <summary>Appends the folded text and returns true, or returns false when the text stays as it is.</summary>
    internal bool TryFold(ReadOnlySpan<char> text, scoped ref FoldingBuffer shortened, scoped ref FoldingBuffer output)
    {
        if (!_isGerman || !GermanSpelling.TryShorten(text, ref shortened))
            return _table.Value.TryFold(text, ref output);
        if (!_table.Value.TryFold(shortened.Written, ref output))
        {
            output.Clear();
            output.Append(shortened.Written);
        }
        return true;
    }
}

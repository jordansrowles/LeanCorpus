using System.Collections.Frozen;

namespace Rowles.LeanCorpus.Analysis.Folding;

/// <summary>What a folding changes, and how it does so for text of any form.</summary>
/// <param name="accentsOnly">Remove every non-spacing mark in every script, and change nothing else.</param>
/// <param name="kept">Letters that stay as they are, each as one character.</param>
internal sealed class FoldingRules(bool accentsOnly, FrozenSet<int> kept)
{
    /// <summary>
    /// Letters without a decomposition in Unicode that people replace by plain letters when they type. The letter
    /// first, then what it becomes.
    /// </summary>
    private static readonly string[] s_plainLetters =
    [
        // Latin-1 and Latin Extended-A, which cover the European languages.
        "ßss", "ẞSS", "æae", "ÆAE", "œoe", "ŒOE", "øo", "ØO", "łl", "ŁL", "đd", "ĐD", "ðd", "ÐD", "þth", "ÞTH",
        "ħh", "ĦH", "ıi", "ŧt", "ŦT", "ŋn", "ŊN", "ĸq", "ŀl", "ĿL", "ŉn", "ẚa",
        // Hausa.
        "ɓb", "ƁB", "ɗd", "ƊD", "ƙk", "ƘK", "ƴy", "ƳY",
        // The sigma at the end of a word, and the micro sign that keyboards have instead of the Greek letter.
        "ςσ", "µμ",
    ];

    private static readonly Dictionary<int, string> s_plain =
        s_plainLetters.ToDictionary(static entry => (int)entry[0], static entry => entry[1..]);

    /// <summary>The characters whose result is looked up in a table. All others stay, or depend on what is around them.</summary>
    public List<int> GetChanging()
    {
        List<int> characters = UnicodeFolding.GetChanging(withCompatible: !accentsOnly);
        if (!accentsOnly)
            characters.AddRange(s_plain.Keys);
        return characters;
    }

    /// <summary>Whether a mark, or a character that can join the one before it, is always removed.</summary>
    public bool IsAlwaysRemoved(int character) =>
        accentsOnly ? kept.Count == 0 && UnicodeFolding.IsNonSpacingMark(character) : IsVowelMark(character);

    /// <summary>Whether the result for a mark, or for a character that can join the one before it, depends on that one.</summary>
    public bool DependsOnContext(int character) =>
        UnicodeFolding.IsJoining(character) || (accentsOnly ? UnicodeFolding.IsNonSpacingMark(character) : UnicodeFolding.IsAccent(character));

    /// <summary>Folds a text of any form, letter by letter.</summary>
    public void Fold(List<int> input, List<int> output)
    {
        foreach (int character in input)
            Expand(character, output);
        UnicodeFolding.Reorder(output);
        RemoveMarks(output);
        // A removed mark may have stood between two that change places.
        UnicodeFolding.Reorder(output);
        UnicodeFolding.Compose(output);
    }

    /// <summary>Stretches an Arabic word, and is not a letter or a mark.</summary>
    public const int Tatweel = 0x0640;

    /// <summary>
    /// Marks that people leave out in Arabic and Hebrew: the short vowels, and the signs for reading aloud. Madda and
    /// hamza stay, because they make another letter.
    /// </summary>
    private static bool IsVowelMark(int character) => character switch
    {
        Tatweel or 0xFB1E => true,
        >= 0x0653 and <= 0x0655 => false,
        (>= 0x0591 and <= 0x05C7) or (>= 0x0610 and <= 0x06ED) or (>= 0x0898 and <= 0x08FF) => UnicodeFolding.IsNonSpacingMark(character),
        _ => false,
    };

    private void Expand(int character, List<int> output)
    {
        int start = output.Count;
        UnicodeFolding.Decompose(character, output);
        if (accentsOnly)
            return;

        for (int i = start; i < output.Count; i++)
        {
            int part = output[i];
            if (kept.Contains(part) || (s_plain.GetValueOrDefault(part) ?? UnicodeFolding.FindCompatible(part)) is not { } plain)
                continue;
            // The replacement is decomposed and replaced in turn, because a full-width letter can have a mark.
            output.RemoveAt(i);
            var letters = new List<int>();
            foreach (char letter in plain)
                Expand(letter, letters);
            output.InsertRange(i, letters);
        }
    }

    private void RemoveMarks(List<int> characters)
    {
        int written = 0, letter = -1;
        for (int i = 0; i < characters.Count; i++)
        {
            int character = characters[i];
            if (accentsOnly ? IsRemovedAccent(characters, letter, character) : IsRemoved(characters, letter, character))
                continue;
            if (UnicodeFolding.CombiningClass(character) == 0 && !UnicodeFolding.IsNonSpacingMark(character))
                letter = written;
            characters[written++] = character;
        }
        characters.RemoveRange(written, characters.Count - written);
    }

    private bool IsRemovedAccent(List<int> characters, int letter, int mark)
    {
        if (!UnicodeFolding.IsNonSpacingMark(mark))
            return false;
        KeepLetter(characters, letter, mark);
        return true;
    }

    private bool IsRemoved(List<int> characters, int letter, int mark)
    {
        if (IsVowelMark(mark))
            return true;
        if (letter < 0 || !UnicodeFolding.IsAccent(mark) || !UnicodeFolding.TakesAccents(characters[letter]))
            return false;
        KeepLetter(characters, letter, mark);
        return true;
    }

    /// <summary>Puts the mark on its letter when the two form a letter that stays.</summary>
    private void KeepLetter(List<int> characters, int letter, int mark)
    {
        if (letter < 0 || kept.Count == 0)
            return;
        int composed = UnicodeFolding.Compose(characters[letter], mark);
        if (kept.Contains(composed))
            characters[letter] = composed;
    }
}

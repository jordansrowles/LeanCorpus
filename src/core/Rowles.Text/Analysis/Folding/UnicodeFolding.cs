namespace Rowles.LeanCorpus.Analysis.Folding;

/// <summary>
/// Canonical decomposition and composition, and the character groups that folding needs, from the tables in
/// <see cref="UnicodeFoldingData"/>. The tables belong to one Unicode version, so the result is the same on every
/// system, unlike <see cref="string.Normalize()"/>.
/// </summary>
internal static class UnicodeFolding
{
    private const int HangulBase = 0xAC00;
    private const int HangulLead = 0x1100;
    private const int HangulVowel = 0x1161;
    private const int HangulTail = 0x11A7;
    private const int HangulLeads = 19;
    private const int HangulVowels = 21;
    private const int HangulTails = 28;
    private const int HangulSyllables = HangulLeads * HangulVowels * HangulTails;

    private static readonly Dictionary<long, int> s_composed = BuildComposed();
    private static readonly HashSet<int> s_joining = [.. s_composed.Keys.Select(static pair => (int)(pair & 0x1FFFFF))];
    private static readonly Dictionary<int, string> s_compatible = BuildCompatible();

    /// <summary>
    /// The characters that can change without looking at the ones around them: those with a canonical decomposition,
    /// without the Hangul syllables, and joined, positional, full-width and half-width letters.
    /// </summary>
    public static List<int> GetChanging(bool withCompatible)
    {
        var characters = new List<int>();
        ReadOnlySpan<ushort> basic = UnicodeFoldingData.Canonical;
        for (int i = 0; i < basic.Length; i += 3)
            characters.Add(basic[i]);
        ReadOnlySpan<int> wide = UnicodeFoldingData.CanonicalWide;
        for (int i = 0; i < wide.Length; i += 3)
            characters.Add(wide[i]);
        if (withCompatible)
            characters.AddRange(s_compatible.Keys);
        return characters;
    }

    /// <summary>The ranges of combining characters: first, last, combining class and kind, four numbers for each.</summary>
    private static ReadOnlySpan<int> Marks => UnicodeFoldingData.Marks;

    /// <summary>All combining characters, and all that can join the one before them.</summary>
    public static List<int> GetContextual()
    {
        List<int> characters = [.. s_joining, .. Enumerable.Range(HangulVowel, HangulVowels), .. Enumerable.Range(HangulTail + 1, HangulTails - 1)];
        for (int i = 0; i < Marks.Length; i += 4)
        {
            for (int mark = Marks[i]; mark <= Marks[i + 1]; mark++)
                characters.Add(mark);
        }
        return characters;
    }

    /// <summary>Appends the full canonical decomposition of a character, not yet in canonical order.</summary>
    public static void Decompose(int codePoint, List<int> output)
    {
        int syllable = codePoint - HangulBase;
        if (syllable is >= 0 and < HangulSyllables)
        {
            output.Add(HangulLead + syllable / (HangulVowels * HangulTails));
            output.Add(HangulVowel + syllable % (HangulVowels * HangulTails) / HangulTails);
            if (syllable % HangulTails != 0)
                output.Add(HangulTail + syllable % HangulTails);
            return;
        }
        while (TryFindCanonical(codePoint, out int first, out int second))
        {
            if (second == 0)
            {
                codePoint = first;
                continue;
            }
            Decompose(first, output);
            codePoint = second;
        }
        output.Add(codePoint);
    }

    /// <summary>The letter that is left of a character without its accents.</summary>
    public static int GetBaseLetter(int codePoint)
    {
        while (TryFindCanonical(codePoint, out int first, out _))
            codePoint = first;
        return codePoint;
    }

    /// <summary>The plain letters of a joined, positional, full-width or half-width letter, or null.</summary>
    public static string? FindCompatible(int codePoint) => s_compatible.GetValueOrDefault(codePoint);

    /// <summary>The character that two characters form together, or -1.</summary>
    public static int Compose(int first, int second)
    {
        int lead = first - HangulLead;
        if (lead is >= 0 and < HangulLeads)
        {
            int vowel = second - HangulVowel;
            return vowel is >= 0 and < HangulVowels ? HangulBase + (lead * HangulVowels + vowel) * HangulTails : -1;
        }
        int syllable = first - HangulBase;
        if (syllable is >= 0 and < HangulSyllables && syllable % HangulTails == 0)
        {
            int tail = second - HangulTail;
            return tail is > 0 and < HangulTails ? first + tail : -1;
        }
        return s_composed.TryGetValue(Pair(first, second), out int composed) ? composed : -1;
    }

    /// <summary>Whether a character can join the one before it.</summary>
    public static bool IsJoining(int codePoint) =>
        s_joining.Contains(codePoint) || codePoint is (>= HangulVowel and < HangulVowel + HangulVowels) or (> HangulTail and < HangulTail + HangulTails);

    /// <summary>The combining class of a character. Zero for everything that starts a new letter.</summary>
    public static int CombiningClass(int codePoint) => FindMark(codePoint) is >= 0 and int at ? Marks[at + 2] : 0;

    /// <summary>Whether a character is a mark of any kind on the letter before it.</summary>
    public static bool IsMark(int codePoint) => FindMark(codePoint) >= 0;

    /// <summary>Whether a character is a non-spacing mark.</summary>
    public static bool IsNonSpacingMark(int codePoint) => FindMark(codePoint) is >= 0 and int at && (Marks[at + 3] & 1) != 0;

    /// <summary>Whether a character is a non-spacing mark used on Latin, Greek and Cyrillic letters.</summary>
    public static bool IsAccent(int codePoint) => FindMark(codePoint) is >= 0 and int at && Marks[at + 3] == 3;

    /// <summary>Whether a character is a Latin, Greek or Cyrillic letter.</summary>
    public static bool TakesAccents(int codePoint)
    {
        ReadOnlySpan<int> letters = UnicodeFoldingData.AccentedScripts;
        int low = 0, high = letters.Length / 2 - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (codePoint < letters[middle * 2]) high = middle - 1;
            else if (codePoint > letters[middle * 2 + 1]) low = middle + 1;
            else return true;
        }
        return false;
    }

    /// <summary>Puts marks in canonical order.</summary>
    public static void Reorder(List<int> characters)
    {
        for (int i = 1; i < characters.Count; i++)
        {
            int character = characters[i];
            int order = CombiningClass(character);
            if (order == 0)
                continue;
            int at = i;
            while (at > 0 && CombiningClass(characters[at - 1]) > order)
            {
                characters[at] = characters[at - 1];
                at--;
            }
            characters[at] = character;
        }
    }

    /// <summary>Joins letters and marks that have a character of their own. Expects canonical order.</summary>
    public static void Compose(List<int> characters)
    {
        int starter = -1, written = 0, lastClass = -1;
        for (int i = 0; i < characters.Count; i++)
        {
            int character = characters[i];
            int order = CombiningClass(character);
            // A mark is blocked when one of the same or a higher class stands between it and the letter.
            if (starter >= 0 && lastClass < order)
            {
                int composed = Compose(characters[starter], character);
                if (composed >= 0)
                {
                    characters[starter] = composed;
                    continue;
                }
            }
            if (order == 0)
            {
                starter = written;
                lastClass = -1;
            }
            else
            {
                lastClass = order;
            }
            characters[written++] = character;
        }
        characters.RemoveRange(written, characters.Count - written);
    }

    private static int FindMark(int codePoint)
    {
        // The usual letters of Latin, Greek and Russian, where there are no marks.
        if (codePoint is < 0x0300 or (>= 0x0370 and < 0x0483))
            return -1;
        ReadOnlySpan<int> marks = Marks;
        int low = 0, high = marks.Length / 4 - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (codePoint < marks[middle * 4]) high = middle - 1;
            else if (codePoint > marks[middle * 4 + 1]) low = middle + 1;
            else return middle * 4;
        }
        return -1;
    }

    private static long Pair(int first, int second) => ((long)first << 21) | (long)second;

    private static bool TryFindCanonical(int codePoint, out int first, out int second)
    {
        first = second = 0;
        if (codePoint < 0xC0)
            return false;
        if (codePoint <= ushort.MaxValue)
        {
            ReadOnlySpan<ushort> basic = UnicodeFoldingData.Canonical;
            int at = FindEntry(basic, (ushort)codePoint);
            if (at >= 0)
            {
                (first, second) = (basic[at + 1], basic[at + 2]);
                return true;
            }
        }
        ReadOnlySpan<int> wide = UnicodeFoldingData.CanonicalWide;
        int wideAt = FindEntry(wide, codePoint);
        if (wideAt < 0)
            return false;
        (first, second) = (wide[wideAt + 1], wide[wideAt + 2]);
        return true;
    }

    /// <summary>Finds a character in a sorted list with three numbers for each.</summary>
    private static int FindEntry<T>(ReadOnlySpan<T> entries, T character) where T : struct, IComparable<T>
    {
        int low = 0, high = entries.Length / 3 - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            int order = character.CompareTo(entries[middle * 3]);
            if (order == 0)
                return middle * 3;
            if (order < 0) high = middle - 1;
            else low = middle + 1;
        }
        return -1;
    }

    private static Dictionary<long, int> BuildComposed()
    {
        var composed = new Dictionary<long, int>();
        foreach (int character in GetChanging(withCompatible: false))
        {
            _ = TryFindCanonical(character, out int first, out int second);
            bool isComposed = second != 0 && CombiningClass(first) == 0 && CombiningClass(character) == 0
                && UnicodeFoldingData.NeverComposed.IndexOf(character) < 0;
            if (isComposed)
                composed.Add(Pair(first, second), character);
        }
        return composed;
    }

    private static Dictionary<int, string> BuildCompatible()
    {
        var compatible = new Dictionary<int, string>();
        ReadOnlySpan<char> data = UnicodeFoldingData.Compatible;
        for (int i = 0; i < data.Length; i += 2 + data[i + 1])
            compatible.Add(data[i], data.Slice(i + 2, data[i + 1]).ToString());
        return compatible;
    }
}

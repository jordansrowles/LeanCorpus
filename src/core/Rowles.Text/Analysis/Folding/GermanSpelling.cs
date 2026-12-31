namespace Rowles.LeanCorpus.Analysis.Folding;

/// <summary>
/// Writes <c>ae</c>, <c>oe</c> and <c>ue</c> as <c>a</c>, <c>o</c> and <c>u</c>, so that both spellings of an umlaut
/// give the same word. Follows the rules of <c>german2</c> of Snowball: <c>ue</c> stays after a vowel or <c>q</c>,
/// as in <c>neue</c> and <c>Quelle</c>.
/// </summary>
internal static class GermanSpelling
{
    private enum Before
    {
        /// <summary>A letter after which <c>u</c> may begin an umlaut.</summary>
        Other,

        /// <summary>A vowel or <c>q</c>, after which <c>ue</c> stays.</summary>
        Vowel,

        /// <summary>The first letter of a written-out umlaut, if <c>e</c> follows.</summary>
        MayBeUmlaut,
    }

    /// <summary>Appends the changed text and returns true, or returns false when there is nothing to change.</summary>
    public static bool TryShorten(ReadOnlySpan<char> text, scoped ref FoldingBuffer output)
    {
        var before = Before.Other;
        int copied = 0;
        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case 'a' or 'A' or 'o' or 'O':
                    before = Before.MayBeUmlaut;
                    break;
                case 'u' or 'U':
                    before = before == Before.Other ? Before.MayBeUmlaut : Before.Vowel;
                    break;
                case 'e' or 'E':
                    // With an accent of its own it is another letter.
                    if (before == Before.MayBeUmlaut && (i + 1 == text.Length || !UnicodeFolding.IsMark(FoldingTable.ReadCharacter(text, i + 1, out _))))
                    {
                        output.Append(text[copied..i]);
                        copied = i + 1;
                    }
                    before = Before.Vowel;
                    break;
                case 'i' or 'I' or 'y' or 'Y' or 'q' or 'Q':
                    before = Before.Vowel;
                    break;
                case <= '\x7F':
                    before = Before.Other;
                    break;
                default:
                    before = Follow(before, FoldingTable.ReadCharacter(text, i, out int width));
                    i += width - 1;
                    break;
            }
        }
        if (copied == 0)
            return false;
        output.Append(text[copied..]);
        return true;
    }

    /// <summary>What follows from a character outside ASCII.</summary>
    private static Before Follow(Before before, int character)
    {
        // An umlaut or accent typed by itself belongs to the letter before it.
        if (UnicodeFolding.IsMark(character))
            return before == Before.Other ? Before.Other : Before.Vowel;
        return UnicodeFolding.GetBaseLetter(character) is 'a' or 'A' or 'e' or 'E' or 'i' or 'I' or 'o' or 'O' or 'u' or 'U' or 'y' or 'Y'
            ? Before.Vowel
            : Before.Other;
    }
}

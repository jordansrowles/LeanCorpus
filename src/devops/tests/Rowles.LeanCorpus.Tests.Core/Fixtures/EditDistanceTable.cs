using System.Text;

namespace Rowles.LeanCorpus.Tests.Core.Fixtures;

/// <summary>
/// The textbook table of the edit distance, to compare the engine with. An edit adds, removes or changes one letter, or
/// swaps two that are next to each other, and no letter is edited twice.
/// </summary>
internal static class EditDistanceTable
{
    /// <summary>Counts the edits between two texts in letters, where a letter is a Unicode character.</summary>
    public static int Distance(string left, string right)
        => Distance<Rune>([.. left.EnumerateRunes()], [.. right.EnumerateRunes()]);

    /// <summary>Counts the edits between two lists of letters.</summary>
    public static int Distance<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) where T : IEquatable<T>
    {
        var table = new int[left.Count + 1, right.Count + 1];
        for (int i = 0; i <= left.Count; i++)
        {
            for (int j = 0; j <= right.Count; j++)
            {
                if (i == 0 || j == 0)
                {
                    table[i, j] = i + j;
                    continue;
                }

                List<int> choices = [table[i - 1, j] + 1, table[i, j - 1] + 1, table[i - 1, j - 1] + (left[i - 1].Equals(right[j - 1]) ? 0 : 1)];
                if (i > 1 && j > 1 && left[i - 1].Equals(right[j - 2]) && left[i - 2].Equals(right[j - 1]))
                    choices.Add(table[i - 2, j - 2] + 1);
                table[i, j] = choices.Min();
            }
        }

        return table[left.Count, right.Count];
    }
}

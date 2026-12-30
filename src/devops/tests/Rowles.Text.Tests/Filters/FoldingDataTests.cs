using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Analysis.Folding;
using Rowles.LeanCorpus.Tests.Folding;

namespace Rowles.Text.Tests.Filters;

/// <summary>
/// Makes the tables of the folding from the Unicode files, and checks them. Run with
/// <c>LEANCORPUS_UPDATE_FOLDING_TABLES=1</c> to write them after a change here or a new Unicode version.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Filters)]
public sealed class FoldingDataTests
{
    private static readonly string[] s_accentScripts = ["Latin", "Greek", "Cyrillic"];
    private static readonly string[] s_joinedScripts = ["Latin", "Greek", "Armenian", "Hebrew"];

    private static string TablePath => Path.Combine(
        RepositoryTemporaryStorage.RepositoryRoot, "src", "core", "Rowles.Text", "Analysis", "Folding", "Generated", "UnicodeFoldingData.g.cs");

    [Fact(DisplayName = "Folding data: the tables are the ones that the Unicode files give")]
    public void Tables_MatchUnicodeFiles()
    {
        string expected = Generate();
        if (Environment.GetEnvironmentVariable("LEANCORPUS_UPDATE_FOLDING_TABLES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TablePath)!);
            File.WriteAllText(TablePath, expected);
        }

        Assert.Equal(expected, File.ReadAllText(TablePath).ReplaceLineEndings("\n"));
    }

    [Fact(DisplayName = "Folding data: composition and decomposition pass the test file of Unicode")]
    public void Normalisation_PassesTheUnicodeTest()
    {
        int checkedLines = 0;
        foreach (string line in UnicodeFiles.ReadLines("NormalizationTest.txt"))
        {
            if (line[0] == '@')
                continue;
            int[][] columns = [.. line.Split(';').Take(5).Select(static column => column.Split(' ').Select(static each => Convert.ToInt32(each, 16)).ToArray())];

            // Columns: the source, its composed form, its decomposed form, and the same two after compatibility changes.
            for (int column = 0; column < 5; column++)
            {
                Assert.Equal(columns[column < 3 ? 1 : 3], Compose(columns[column]));
                Assert.Equal(columns[column < 3 ? 2 : 4], Decompose(columns[column]));
            }
            checkedLines++;
        }
        Assert.InRange(checkedLines, 20_000, int.MaxValue);
    }

    private static List<int> Decompose(int[] text)
    {
        var output = new List<int>();
        foreach (int character in text)
            UnicodeFolding.Decompose(character, output);
        UnicodeFolding.Reorder(output);
        return output;
    }

    private static List<int> Compose(int[] text)
    {
        List<int> output = Decompose(text);
        UnicodeFolding.Compose(output);
        return output;
    }

    #region Making the tables

    private static string Generate()
    {
        var scripts = UnicodeFiles.ReadScripts();
        var characters = UnicodeFiles.ReadCharacters().ToArray();
        var canonical = new List<string>();
        var canonicalWide = new List<string>();
        var compatible = new StringBuilder();
        var marks = new List<(int First, int Last, int Class, int Flags)>();
        var letters = new List<(int First, int Last)>();
        foreach (var (character, category, combiningClass, decomposition) in characters)
        {
            string script = scripts.GetValueOrDefault(character, string.Empty);
            string[] parts = decomposition.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string tag = parts is [['<', ..], ..] ? parts[0] : string.Empty;
            int[] targets = [.. parts.Skip(tag.Length == 0 ? 0 : 1).Select(static part => Convert.ToInt32(part, 16))];
            if (targets.Length > 0 && tag.Length == 0)
            {
                int[] entry = [character, targets[0], targets.ElementAtOrDefault(1)];
                (entry.Max() > 0xFFFF ? canonicalWide : canonical).Add(string.Join(", ", entry.Select(static each => $"0x{each:X4}")));
            }
            else if (targets.Length > 0 && IsJoinedOrShaped(character, category, script, tag))
            {
                // The shapes of the Arabic vowel marks stand on a space, which is not part of the text.
                if (targets[0] == 0x20)
                    targets = targets[1..];
                if (!targets.Contains(0x20) && targets.Length > 0)
                    compatible.Append(Escape(character)).Append(Escape(targets.Length)).AppendJoin(string.Empty, targets.Select(Escape));
            }

            if (category[0] == 'M')
            {
                int flags = (category == "Mn" ? 1 : 0) | (script == "Inherited" || s_accentScripts.Contains(script) ? 2 : 0);
                if (marks.Count > 0 && marks[^1] is var last && last.Last == character - 1 && last.Class == combiningClass && last.Flags == flags)
                    marks[^1] = last with { Last = character };
                else
                    marks.Add((character, character, combiningClass, flags));
            }
            if (category[0] == 'L' && s_accentScripts.Contains(script))
            {
                if (letters.Count > 0 && letters[^1].Last == character - 1)
                    letters[^1] = letters[^1] with { Last = character };
                else
                    letters.Add((character, character));
            }
        }

        var output = new StringBuilder();
        output.Append("""
            // <auto-generated>
            // Made from the files of Unicode 17.0.0 by FoldingDataTests. Do not edit: run that test with
            // LEANCORPUS_UPDATE_FOLDING_TABLES=1.
            // Copyright © 1991-2026 Unicode, Inc. See THIRD-PARTY-NOTICES.md.
            // </auto-generated>
            #nullable enable

            namespace Rowles.LeanCorpus.Analysis.Folding;

            /// <summary>The parts of Unicode 17.0.0 that text folding needs.</summary>
            internal static class UnicodeFoldingData
            {

            """.ReplaceLineEndings("\n"));
        Write("The character, and the one or two characters it stands for (0 for none).", "ushort", "Canonical", canonical, 6);
        Write("The same, where one of the three is outside the basic plane.", "int", "CanonicalWide", canonicalWide, 6);
        Write("Characters that are taken apart but never put together.", "int", "NeverComposed",
            [.. UnicodeFiles.ReadLines("CompositionExclusions.txt").Select(static line => $"0x{line.Trim()}")], 12);
        Write("Combining characters: first, last, combining class, and 1 for a mark without width, 2 for one used on Latin, Greek and Cyrillic letters, 3 for both.",
            "int", "Marks", [.. marks.Select(static mark => $"0x{mark.First:X4}, 0x{mark.Last:X4}, {mark.Class}, {mark.Flags}")], 5);
        Write("The first and last of each range of Latin, Greek and Cyrillic letters.", "int", "AccentedScripts",
            [.. letters.Select(static range => $"0x{range.First:X4}, 0x{range.Last:X4}")], 8);
        output.Append("    /// <summary>Joined, positional, full-width and half-width letters: the character, the length, and the plain letters.</summary>\n");
        output.Append("    public static ReadOnlySpan<char> Compatible =>\n");
        string data = compatible.ToString();
        for (int i = 0; i < data.Length; i += 120)
            output.Append(CultureInfo.InvariantCulture, $"        \"{data.AsSpan(i, Math.Min(120, data.Length - i))}\"{(i + 120 < data.Length ? " +" : ";")}\n");
        return output.Append("}\n").ToString();

        void Write(string summary, string type, string name, List<string> entries, int perLine)
        {
            output.Append(CultureInfo.InvariantCulture, $"    /// <summary>{summary}</summary>\n    public static ReadOnlySpan<{type}> {name} =>\n    [\n");
            foreach (string[] line in entries.Chunk(perLine))
                output.Append("        ").AppendJoin(", ", line).Append(",\n");
            output.Append("    ];\n\n");
        }
    }

    private static bool IsJoinedOrShaped(int character, string category, string script, string tag) => tag switch
    {
        "<wide>" or "<narrow>" => true,
        "<initial>" or "<medial>" or "<final>" or "<isolated>" => category[0] == 'L',
        "<compat>" => category[0] == 'L' && s_joinedScripts.Contains(script),
        // The wide letters of Hebrew.
        "<font>" => character is >= 0xFB21 and <= 0xFB28,
        _ => false,
    };

    private static string Escape(int character) => $"\\u{character:X4}";

    #endregion
}

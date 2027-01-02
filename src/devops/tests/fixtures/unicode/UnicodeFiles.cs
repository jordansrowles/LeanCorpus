using System.IO.Compression;
using System.Security.Cryptography;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Folding;

/// <summary>
/// Reads the files of Unicode 17.0.0 that are kept, compressed and unchanged, beside this file. They come from
/// https://www.unicode.org/Public/17.0.0/ucd/. A changed file fails.
/// </summary>
internal static class UnicodeFiles
{
    private static readonly Dictionary<string, string> s_hashes = new(StringComparer.Ordinal)
    {
        ["UnicodeData.txt"] = "2e1efc1dcb59c575eedf5ccae60f95229f706ee6d031835247d843c11d96470c",
        ["Scripts.txt"] = "9f5e50d3abaee7d6ce09480f325c706f485ae3240912527e651954d2d6b035bf",
        ["NormalizationTest.txt"] = "5019ffd530751a741900c849c0e010332f142a3612234639bd200b82138a87db",
        ["CompositionExclusions.txt"] = "2f239196ef3b5b61db5cc476e9bd80f534d15aa1b74e1be1dea5d042a344c85f",
    };

    /// <summary>The lines of a file, without comments and empty lines.</summary>
    public static IReadOnlyList<string> ReadLines(string name)
    {
        string path = Path.Combine(RepositoryTemporaryStorage.RepositoryRoot, "src", "devops", "tests", "fixtures", "unicode", name + ".gz");
        using var content = new MemoryStream();
        using (var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress))
            gzip.CopyTo(content);
        Assert.Equal(s_hashes[name], Convert.ToHexStringLower(SHA256.HashData(content.ToArray())));

        content.Position = 0;
        var lines = new List<string>();
        using var reader = new StreamReader(content);
        while (reader.ReadLine() is { } line)
        {
            line = line.Split('#')[0].Trim();
            if (line.Length > 0)
                lines.Add(line);
        }
        return lines;
    }

    /// <summary>Every character with its category, combining class and decomposition. Ranges are written out.</summary>
    public static IEnumerable<(int Character, string Category, int Class, string Decomposition)> ReadCharacters()
    {
        int first = -1;
        foreach (string[] fields in ReadLines("UnicodeData.txt").Select(static line => line.Split(';')))
        {
            int character = Convert.ToInt32(fields[0], 16);
            if (fields[1].EndsWith(", First>", StringComparison.Ordinal))
                first = character;
            int from = fields[1].EndsWith(", Last>", StringComparison.Ordinal) ? first + 1 : character;
            for (int each = from; each <= character; each++)
                yield return (each, fields[2], int.Parse(fields[3], System.Globalization.CultureInfo.InvariantCulture), fields[5]);
        }
    }

    /// <summary>The script of every character that has one.</summary>
    public static Dictionary<int, string> ReadScripts()
    {
        var scripts = new Dictionary<int, string>();
        foreach (string[] fields in ReadLines("Scripts.txt").Select(static line => line.Split(';')))
        {
            string[] range = fields[0].Trim().Split("..");
            for (int each = Convert.ToInt32(range[0], 16); each <= Convert.ToInt32(range[^1], 16); each++)
                scripts.Add(each, fields[1].Trim());
        }
        return scripts;
    }
}

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.ReleaseBenchmarks.Protocol;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;

public sealed record TermPair(string First, string Second);

public sealed record TimestampWindow(double Minimum, double Maximum);

/// <summary>
/// The frozen query stream, derived once from the corpus and reused unchanged by every version.
/// Terms are lower-case ASCII words outside the default stop list, so every release's default analyser
/// indexes them as written.
/// </summary>
public sealed record ReleaseQueries(
    int SchemaVersion,
    int HarnessVersion,
    int DocumentCount,
    string RecordsSha256,
    IReadOnlyList<string> HighTerms,
    IReadOnlyList<string> MedTerms,
    IReadOnlyList<string> LowTerms,
    IReadOnlyList<TermPair> HighHighPairs,
    IReadOnlyList<TermPair> HighMedPairs,
    IReadOnlyList<TermPair> HighLowPairs,
    IReadOnlyList<IReadOnlyList<string>> TwoWordPhrases,
    IReadOnlyList<IReadOnlyList<string>> ThreeWordPhrases,
    IReadOnlyList<string> Prefixes,
    IReadOnlyList<string> Wildcards,
    IReadOnlyList<string> Misspellings,
    IReadOnlyList<TimestampWindow> OnePercentWindows,
    IReadOnlyList<TimestampWindow> TenPercentWindows,
    IReadOnlyList<string> DocumentIds)
{
    /// <summary>Queries per family. One benchmark invocation runs the whole family once.</summary>
    public const int FamilySize = 25;

    private const int PhraseSampleSize = 20_000;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "for", "if", "in", "into", "is", "it", "no", "not",
        "of", "on", "or", "such", "that", "the", "their", "then", "there", "these", "they", "this", "to", "was", "will", "with"
    };

    public static ReleaseQueries Derive(string recordsPath)
    {
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        var pairs = new Dictionary<string, int>(StringComparer.Ordinal);
        var triples = new Dictionary<string, int>(StringComparer.Ordinal);
        var timestamps = new List<double>();
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in ReleaseCorpus.Read(recordsPath))
        {
            seen.Clear();
            string? previous = null, beforePrevious = null;
            foreach (var (word, adjacent) in Words(record.Text))
            {
                if (!adjacent)
                    previous = beforePrevious = null;
                var usable = IsQueryTerm(word);
                if (usable && seen.Add(word))
                    CollectionsMarshal.GetValueRefOrAddDefault(frequencies, word, out _)++;
                if (usable && previous is not null && ids.Count < PhraseSampleSize)
                {
                    CollectionsMarshal.GetValueRefOrAddDefault(pairs, $"{previous} {word}", out _)++;
                    if (beforePrevious is not null)
                        CollectionsMarshal.GetValueRefOrAddDefault(triples, $"{beforePrevious} {previous} {word}", out _)++;
                }
                beforePrevious = usable ? previous : null;
                previous = usable ? word : null;
            }
            ids.Add(record.Id);
            timestamps.Add(record.Timestamp);
        }
        timestamps.Sort();

        // Lucene's nightly buckets expressed as document fractions, so they hold at any corpus size.
        var high = SelectTerms(frequencies, ids.Count, 0.04, 0.40, "high");
        var med = SelectTerms(frequencies, ids.Count, 0.015, 0.04, "med");
        var low = SelectTerms(frequencies, ids.Count, 0.003, 0.004, "low");
        return new ReleaseQueries(
            ReleaseProtocol.SchemaVersion,
            ReleaseProtocol.HarnessVersion,
            ids.Count,
            Sha256File(recordsPath),
            high, med, low,
            Pair(high, high), Pair(high, med), Pair(high, low),
            SelectPhrases(pairs, "two-word"),
            SelectPhrases(triples, "three-word"),
            [.. med.Select(static term => term[..4])],
            [.. med.Select(static term => $"{term[..3]}*{term[^1]}")],
            [.. med.Select(static term => term.Remove(term.Length / 2, 1))],
            Windows(timestamps, 0.01),
            Windows(timestamps, 0.10),
            [.. Enumerable.Range(0, FamilySize).Select(index => ids[(int)((index + 0.5) * ids.Count / FamilySize)])]);
    }

    public static (ReleaseQueries Queries, string Sha256) Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var queries = JsonSerializer.Deserialize<ReleaseQueries>(bytes, ReleaseProtocol.Json)
            ?? throw new InvalidDataException("The frozen query file is empty.");
        if (queries.SchemaVersion != ReleaseProtocol.SchemaVersion || queries.HarnessVersion != ReleaseProtocol.HarnessVersion)
            throw new InvalidDataException("The frozen query file belongs to a different harness version. Derive it again.");
        return (queries, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    public void Save(string path) => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(this, ReleaseProtocol.Json));

    private static IReadOnlyList<string> SelectTerms(Dictionary<string, int> frequencies, int documents, double minimum, double maximum, string bucket)
    {
        var selected = frequencies
            .Where(pair => pair.Key.Length >= 5 && pair.Value >= minimum * documents && pair.Value < maximum * documents)
            .Select(static pair => pair.Key).OrderBy(term => StableKey(bucket, term), StringComparer.Ordinal).Take(FamilySize).ToArray();
        return selected.Length == FamilySize ? selected
            : throw new InvalidDataException($"The corpus has only {selected.Length} {bucket}-frequency terms; {FamilySize} are required.");
    }

    private static IReadOnlyList<IReadOnlyList<string>> SelectPhrases(Dictionary<string, int> phrases, string kind)
    {
        var selected = phrases.Where(static pair => pair.Value >= 5).Select(static pair => pair.Key)
            .OrderBy(phrase => StableKey(kind, phrase), StringComparer.Ordinal).Take(FamilySize)
            .Select(static phrase => (IReadOnlyList<string>)phrase.Split(' ')).ToArray();
        return selected.Length == FamilySize ? selected
            : throw new InvalidDataException($"The corpus has only {selected.Length} {kind} phrases; {FamilySize} are required.");
    }

    private static TermPair[] Pair(IReadOnlyList<string> first, IReadOnlyList<string> second) =>
        [.. first.Select((term, index) => new TermPair(term, second[(index + 7) % second.Count]))];

    private static TimestampWindow[] Windows(List<double> sorted, double fraction)
    {
        var width = Math.Max(1, (int)(sorted.Count * fraction));
        return [.. Enumerable.Range(0, FamilySize).Select(index =>
        {
            var start = (int)((long)index * (sorted.Count - width) / FamilySize);
            return new TimestampWindow(sorted[start], sorted[start + width - 1]);
        })];
    }

    /// <summary>Splits on anything that is not an ASCII letter. Words are adjacent when one space separates them.</summary>
    private static IEnumerable<(string Word, bool Adjacent)> Words(string text)
    {
        var previousEnd = -1;
        for (var index = 0; index < text.Length;)
        {
            if (!char.IsLetterOrDigit(text[index]))
            {
                index++;
                continue;
            }
            var start = index;
            while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] is '\'' or '-' or '_' or '’'))
                index++;
            yield return (text[start..index].ToLowerInvariant(), previousEnd == start - 1 && start > 0 && text[start - 1] == ' ');
            previousEnd = index;
        }
    }

    private static bool IsQueryTerm(string word) =>
        word.Length >= 3 && word.All(char.IsAsciiLetterLower) && !StopWords.Contains(word);

    private static string StableKey(string salt, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"release-benchmarks/1/{salt}/{value}")));

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

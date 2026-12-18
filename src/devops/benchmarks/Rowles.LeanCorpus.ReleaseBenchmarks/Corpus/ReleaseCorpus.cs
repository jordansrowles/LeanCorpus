using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;

/// <summary>The fields of one DataForge Wikipedia record that the scenarios index.</summary>
public sealed record ReleaseRecord(string Id, string Title, double Timestamp, string Text);

public static class ReleaseCorpus
{
    private sealed record RecordLine(string Id, string Title, DateTimeOffset RevisionTimestampUtc, string Text);

    /// <summary>Reads records in their frozen order.</summary>
    public static IEnumerable<ReleaseRecord> Read(string recordsPath, int limit = int.MaxValue)
    {
        using var reader = new StreamReader(recordsPath, new UTF8Encoding(false, true), false, 1 << 20);
        for (var count = 0; count < limit && reader.ReadLine() is { } line; count++)
        {
            var record = JsonSerializer.Deserialize<RecordLine>(line)
                ?? throw new InvalidDataException($"Record {count + 1} is empty.");
            yield return new ReleaseRecord(record.Id, record.Title, record.RevisionTimestampUtc.ToUnixTimeSeconds(), record.Text);
        }
    }

    /// <summary>
    /// Writes a deterministic Zipf-distributed corpus in the Wikipedia record shape. It validates adapters
    /// and the pipeline; its timings are never published.
    /// </summary>
    public static void WriteSmoke(string recordsPath, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1_000);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(recordsPath))!);
        var random = new StableRandom(42);
        var cumulative = new double[6_000];
        double total = 0;
        for (var rank = 0; rank < cumulative.Length; rank++)
            cumulative[rank] = total += 1.0 / (rank + 10);
        var start = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var writer = new StreamWriter(recordsPath, false, new UTF8Encoding(false)) { NewLine = "\n" };
        var text = new StringBuilder();
        for (var index = 0; index < count; index++)
        {
            text.Clear();
            var words = 60 + random.Next(120);
            for (var word = 0; word < words; word++)
            {
                var rank = Array.BinarySearch(cumulative, random.NextDouble() * total);
                text.Append(word == 0 ? "" : word % 17 == 0 ? ". " : " ").Append(Word(rank < 0 ? ~rank : rank));
                if (word % 23 == 0)
                    text.Append(" the common phrase marker");
            }
            writer.WriteLine(JsonSerializer.Serialize(new RecordLine(
                $"enwiki-{(index + 1).ToString(CultureInfo.InvariantCulture)}",
                $"Article {Word(index % cumulative.Length)}",
                start.AddMinutes(random.Next(3_000_000)),
                text.ToString())));
        }
    }

    private static string Word(int rank)
    {
        const string Consonants = "bcdfghklmnprstvz";
        const string Vowels = "aeiou";
        var value = rank + 1_000;
        var word = new StringBuilder(8);
        for (var syllable = 0; syllable < 3; syllable++)
        {
            word.Append(Consonants[value % Consonants.Length]);
            value /= Consonants.Length;
            word.Append(Vowels[(value + syllable) % Vowels.Length]);
            value = (value / Vowels.Length) + (rank % 31) * (syllable + 1);
        }
        return word.Append(Consonants[rank % Consonants.Length]).Append(Vowels[rank / Consonants.Length % Vowels.Length]).ToString();
    }

    /// <summary>SplitMix64, so the smoke corpus does not depend on the runtime's random algorithm.</summary>
    private sealed class StableRandom(ulong seed)
    {
        private ulong state = seed;

        public int Next(int exclusiveMaximum) => (int)(NextUInt64() % (ulong)exclusiveMaximum);

        public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

        private ulong NextUInt64()
        {
            var value = state += 0x9E3779B97F4A7C15;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EB;
            return value ^ (value >> 31);
        }
    }
}

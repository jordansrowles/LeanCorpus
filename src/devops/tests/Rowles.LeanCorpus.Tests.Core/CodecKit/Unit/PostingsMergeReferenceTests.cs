using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>Merged postings must be the same bytes as those written at once from the documents that are left.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class PostingsMergeReferenceTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] Fields = ["body", "bodyish", "title"];

    [Theory(DisplayName = "Postings: A merge writes what writing the remaining documents at once would")]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(3, true, false)]
    [InlineData(4, true, false)]
    [InlineData(5, true, true)]
    [InlineData(6, false, true)]
    [InlineData(7, true, true)]
    [InlineData(8, false, false)]
    public void Merge_EqualsWritingAtOnce(int seed, bool sorted, bool oldLayout)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string root = Path.Combine(fixture.Path, $"postings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        int sourceCount = random.Next(1, 6);
        int[] documentCounts = [.. Enumerable.Range(0, sourceCount).Select(_ => random.Next(1, 500))];
        int[][] maps = MapDocuments(random, documentCounts, sorted);
        var expected = new SortedDictionary<string, Term>(StringComparer.Ordinal);
        var sources = new List<StreamingPostingsMerger.Source>();
        for (int source = 0; source < sourceCount; source++)
        {
            string path = Path.Combine(root, $"source{source}");
            var norms = Fields.Where(_ => random.Next(4) != 0).ToDictionary(static field => field,
                _ => Enumerable.Range(0, documentCounts[source]).Select(_ => random.NextSingle()).ToArray());
            NormsWriter.Write(path + ".nrm", norms, docCount: documentCounts[source]);
            var stored = NormsReader.Read(new IndexInput(path + ".nrm")).Norms;
            // A field stores positions and payloads in some segments and not in others.
            var positions = Fields.ToDictionary(static field => field, _ => random.Next(4) != 0);
            var payloads = Fields.ToDictionary(static field => field, field => positions[field] && random.Next(2) == 0);

            var terms = new SortedDictionary<string, Term>(StringComparer.Ordinal);
            for (int number = 0; number < 60; number++)
            {
                string field = Fields[random.Next(Fields.Length)];
                var term = new Term(random.Next(5) != 0, positions[field], payloads[field]);
                int step = random.Next(1, 40);
                for (int document = random.Next(step); document < documentCounts[source]; document += random.Next(1, step + 1))
                {
                    int frequency = random.Next(1, random.Next(10) == 0 ? 300 : 5);
                    byte norm = stored.TryGetValue(field, out var bytes) ? bytes[document] : (byte)0;
                    term.Postings.Add(document, new Posting(frequency, norm, RandomPositions(random, term, frequency)));
                }

                if (term.Postings.Count > 0)
                    terms[$"{field}\0w{random.Next(40)}"] = term;
            }

            bool old = oldLayout && source % 2 == 0;
            Write(path, terms, old);
            foreach (var (name, term) in terms)
            {
                if (!expected.TryGetValue(name, out var merged))
                    expected.Add(name, merged = new Term(false, false, false));
                merged.HasFrequencies |= term.HasFrequencies;
                merged.HasPositions |= term.HasPositions;
                merged.HasPayloads |= term.HasPayloads;
                // A source that stores the numbers of positions passes them on without comparing them with the frequencies.
                bool storedCounts = term.HasPositions && (old || term.Postings.Values.Any(posting => posting.Positions.Count != (term.HasFrequencies ? posting.Frequency : 1)));
                foreach (var (document, posting) in term.Postings.Where(posting => maps[source][posting.Key] >= 0))
                    merged.Postings.Add(maps[source][document], posting with { Frequency = term.HasFrequencies ? posting.Frequency : 1, StoredCount = storedCounts });
            }

            sources.Add(new StreamingPostingsMerger.Source { OpenInput = extension => new IndexInput(path + extension), DocIdMap = maps[source] });
        }

        string actualPath = Path.Combine(root, "merged"), expectedPath = Path.Combine(root, "expected");
        StreamingPostingsMerger.Merge(sources, actualPath + ".pos", actualPath + ".dic");
        Write(expectedPath, expected, oldLayout: false);

        Assert.Equal(File.ReadAllBytes(expectedPath + ".pos"), File.ReadAllBytes(actualPath + ".pos"));
        Assert.Equal(File.ReadAllBytes(expectedPath + ".dic"), File.ReadAllBytes(actualPath + ".dic"));
        TestDirectoryFixture.TryDeleteDirectory(root);
    }

    [Fact(DisplayName = "Postings: Merging many terms allocates little for each")]
    public void Merge_AllocatesLittlePerTerm()
    {
        const int terms = 20_000;
        string root = Path.Combine(fixture.Path, $"postings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var sources = new List<StreamingPostingsMerger.Source>();
        for (int source = 0; source < 2; source++)
        {
            string path = Path.Combine(root, $"source{source}");
            NormsWriter.Write(path + ".nrm", new Dictionary<string, float[]>(), docCount: 1);
            var postings = new SortedDictionary<string, Term>(StringComparer.Ordinal);
            for (int number = 0; number < terms; number++)
            {
                var term = new Term(true, true, false);
                term.Postings.Add(0, new Posting(2, 0, [(1, []), (1, [])]));
                postings.Add($"body\0{number:D6}", term);
            }

            Write(path, postings, oldLayout: false);
            sources.Add(new StreamingPostingsMerger.Source { OpenInput = extension => new IndexInput(path + extension), DocIdMap = [source] });
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        StreamingPostingsMerger.Merge(sources, Path.Combine(root, "merged.pos"), Path.Combine(root, "merged.dic"));
        long perTerm = (GC.GetAllocatedBytesForCurrentThread() - before) / terms;
        Assert.True(perTerm < 700, $"Merging allocated {perTerm} bytes for each term.");
    }

    /// <summary>Numbers the documents that are left: source after source, or mixed as in a sorted index.</summary>
    private static int[][] MapDocuments(Random random, int[] documentCounts, bool sorted)
    {
        int dropped = random.Next(3) * 10;
        int[][] maps = [.. documentCounts.Select(static count => Enumerable.Repeat(-1, count).ToArray())];
        var kept = documentCounts
            .SelectMany((count, source) => Enumerable.Range(0, count).Select(document => (source, document)))
            .Where(_ => random.Next(100) >= dropped);
        if (sorted)
            kept = kept.OrderBy(_ => random.Next()).ToArray();
        int next = 0;
        foreach (var (source, document) in kept)
            maps[source][document] = next++;
        if (sorted)
        {
            // Each source is sorted already, so its documents keep their order.
            foreach (int[] map in maps)
            {
                int[] ids = [.. map.Where(static id => id >= 0).Order()];
                int index = 0;
                for (int document = 0; document < map.Length; document++)
                {
                    if (map[document] >= 0)
                        map[document] = ids[index++];
                }
            }
        }

        return maps;
    }

    private static List<(int Delta, byte[] Payload)> RandomPositions(Random random, Term term, int frequency)
    {
        var positions = new List<(int, byte[])>();
        if (term.HasPositions)
        {
            for (int i = 0; i < frequency; i++)
            {
                byte[] payload = term.HasPayloads ? new byte[random.Next(20) == 0 ? random.Next(300) : random.Next(3)] : [];
                random.NextBytes(payload);
                positions.Add((random.Next(20) == 0 ? random.Next(3_000_000) : random.Next(100), payload));
            }
        }

        return positions;
    }

    private static void Write(string path, SortedDictionary<string, Term> terms, bool oldLayout)
    {
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var file = new IndexOutput(path + ".pos"))
        {
            if (oldLayout)
            {
                using var scope = CodecFileHeader.BeginStreamingWrite(file, PostingsFileHeader.V3);
                WriteOldLayout(path, file, terms, offsets);
            }
            else
            {
                using var frame = CodecFileWriter.Begin(file, CodecCatalog.Default.GetFile("leancorpus.postings.data"));
                WriteTerms(frame.Output, terms, offsets);
                frame.Complete();
            }
        }

        TermDictionaryWriter.Write(path + ".dic", [.. offsets.Keys], offsets);
    }

    private static void WriteTerms(ISequentialIndexOutput output, SortedDictionary<string, Term> terms, Dictionary<string, long> offsets)
    {
        var encoder = new PostingsTermEncoder(output);
        foreach (var (name, term) in terms)
        {
            encoder.StartTerm(term.HasFrequencies, term.HasPositions, term.HasPayloads);
            foreach (var (document, posting) in term.Postings)
                encoder.AddPosting(document, posting.Frequency, posting.Norm, posting.StoredCount ? -1 : posting.Positions.Count);
            encoder.FinishDocuments();
            if (term.HasPositions)
            {
                foreach (var posting in term.Postings.Values)
                {
                    encoder.StartDocumentPositions(posting.Positions.Count);
                    WritePositions(output, posting, term.HasPayloads);
                }
            }

            long offset = encoder.FinishTerm();
            if (offset >= 0)
                offsets.Add(name, offset);
        }
    }

    /// <summary>Format 3 puts a term's metadata first, so the length of its documents has to be known before.</summary>
    private static void WriteOldLayout(
        string path, ISequentialIndexOutput output, SortedDictionary<string, Term> terms, Dictionary<string, long> offsets)
    {
        foreach (var (name, term) in terms)
        {
            var (documents, skipStart) = Encode(path + ".tmp", term);
            offsets.Add(name, output.Position);
            output.WriteInt32(term.Postings.Count);
            output.WriteInt64(output.Position + sizeof(long) + 3 + skipStart);
            output.WriteBoolean(term.HasFrequencies);
            output.WriteBoolean(term.HasPositions);
            output.WriteBoolean(term.HasPayloads);
            output.WriteBytes(documents);
            if (!term.HasPositions)
                continue;
            foreach (var posting in term.Postings.Values)
            {
                output.WriteVarInt(posting.Positions.Count);
                WritePositions(output, posting, term.HasPayloads);
            }
        }
    }

    private static (byte[] Documents, long SkipStart) Encode(string path, Term term)
    {
        long skipStart;
        using (var scratch = new IndexOutput(path))
        {
            using var writer = new BlockPostingsWriter(scratch, PostingsFileHeader.V4);
            writer.StartTerm();
            foreach (var (document, posting) in term.Postings)
                writer.AddPosting(document, posting.Frequency, posting.Norm);
            skipStart = writer.FinishTerm().SkipOffset;
        }

        return (File.ReadAllBytes(path), skipStart);
    }

    private static void WritePositions(ISequentialIndexOutput output, Posting posting, bool payloads)
    {
        foreach (var (delta, payload) in posting.Positions)
        {
            output.WriteVarInt(delta);
            if (!payloads)
                continue;
            output.WriteVarInt(payload.Length);
            output.WriteBytes(payload);
        }
    }

    private sealed class Term(bool frequencies, bool positions, bool payloads)
    {
        internal bool HasFrequencies { get; set; } = frequencies;
        internal bool HasPositions { get; set; } = positions;
        internal bool HasPayloads { get; set; } = payloads;
        internal SortedDictionary<int, Posting> Postings { get; } = [];
    }

    private sealed record Posting(int Frequency, byte Norm, List<(int Delta, byte[] Payload)> Positions, bool StoredCount = false);
}

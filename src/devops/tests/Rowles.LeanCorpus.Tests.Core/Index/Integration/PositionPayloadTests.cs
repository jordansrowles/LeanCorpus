using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Positions and payloads read back exactly as they were written, for rare and common words, however the cursor is
/// moved, and after merging segments that stored different things.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class PositionPayloadTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    #region Reading

    [Fact(DisplayName = "Payloads: Rare and very common words read back every position and payload")]
    public void EveryWord_ReadsBackPositionsAndPayloads()
    {
        // One document more than the limit up to which all of a word's documents are read at once.
        const int documents = 65_537;
        string path = Path.Combine(fixture.Path, "common");
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new MarkedAnalyser(), StorePayloads = true, MergeThreshold = 100 }))
        {
            for (int id = 0; id < documents; id++)
                writer.AddDocument(CommonDocument(id));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        foreach (string word in new[] { "every", "most", "third", "block", "over", "one" })
        {
            var expected = Enumerable.Range(0, documents).Select(id => (Id: id, Places: Places(CommonText(id), word))).Where(static entry => entry.Places.Count > 0).ToList();
            // Not a using variable, because the cursor is a struct and has to be passed by reference.
            var postings = reader.GetPostingsEnumWithPositions("body\0" + word);
            try
            {
                Assert.Equal(expected.Count, postings.DocFreq);
                Assert.True(postings.DocId is -1 or int.MaxValue);
                Assert.True(postings.GetCurrentPositions().IsEmpty);
                Assert.True(postings.GetPayload(0).IsEmpty);

                foreach (var (id, places) in expected)
                {
                    Assert.True(postings.MoveNext());
                    RequireCurrent(ref postings, id, places);
                }

                Assert.False(postings.MoveNext());
                RequireFinished(ref postings);

                // Every third document through the call that also returns the frequency.
                postings.Reset();
                foreach (var (id, places) in expected)
                {
                    Assert.True(postings.MoveNext(out int document, out int frequency));
                    Assert.Equal((id, places.Count), (document, frequency));
                    if (id % 3 == 0)
                        RequireCurrent(ref postings, id, places);
                }

                Assert.False(postings.MoveNext(out int none, out int one));
                Assert.Equal((-1, 1), (none, one));
                RequireFinished(ref postings);

                // Jumps of growing length, to documents that hold the word and to those that do not.
                postings.Reset();
                int at = 0;
                for (int target = 0, step = 1; at < expected.Count; target += step, step += 7)
                {
                    at = expected.FindIndex(at, entry => entry.Id >= target);
                    Assert.Equal(at >= 0, postings.Advance(target));
                    if (at < 0)
                        break;
                    RequireCurrent(ref postings, expected[at].Id, expected[at].Places);
                }

                Assert.False(postings.Advance(documents));
                RequireFinished(ref postings);
            }
            finally
            {
                postings.Dispose();
            }
        }
    }

    [Fact(DisplayName = "Payloads: A payload is not returned for a document whose positions were not read")]
    public void PayloadOfAnotherDocument_IsNotReturned()
    {
        string path = Path.Combine(fixture.Path, "stale");
        using var directory = new MMapDirectory(path);
        WriteSegment(directory, payloads: true, FieldIndexOptions.DocsAndFreqsAndPositions, [(0, "word|a"), (1, "word|b")]);
        using var searcher = new IndexSearcher(directory);
        var postings = Assert.Single(searcher.GetSegmentReaders()).GetPostingsEnumWithPositions("body\0word");
        try
        {
            Assert.True(postings.MoveNext());
            RequireCurrent(ref postings, 0, [(0, "a")]);
            Assert.True(postings.MoveNext());
            Assert.True(postings.GetPayload(0).IsEmpty);
            RequireCurrent(ref postings, 1, [(0, "b")]);
        }
        finally
        {
            postings.Dispose();
        }
    }

    private static LeanDocument CommonDocument(int id)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", CommonText(id), stored: false));
        return document;
    }

    private static string CommonText(int id)
    {
        string text = $"every|{id % 1000}";
        if (id < 65_536) text += " most";
        if (id % 3 == 0) text += $" third|{new string('x', id % 5)} gap third third|{id}";
        if (id % 100 == 7 && id < 12_800) text += " block|b";
        if (id % 100 == 7 && id < 12_900) text += " over|o";
        if (id == 40_000) text += " one|1";
        // Far more places than in the documents before it, so that what holds them has to grow.
        if (id == 30_000) text += string.Concat(Enumerable.Range(0, 200).Select(static i => $" third|{i}"));
        return text;
    }

    private static void RequireCurrent(ref PostingsEnum postings, int id, IReadOnlyList<(int Position, string Payload)> places)
    {
        Assert.Equal((id, places.Count, false), (postings.DocId, postings.Freq, postings.IsExhausted));
        // Twice, because the second read comes from what the first one kept.
        for (int read = 0; read < 2; read++)
        {
            var positions = postings.GetCurrentPositions();
            Assert.Equal(places.Count, positions.Length);
            for (int i = 0; i < places.Count; i++)
                Assert.Equal(places[i], (positions[i], System.Text.Encoding.ASCII.GetString(postings.GetPayload(i))));
        }

        Assert.True(postings.GetPayload(-1).IsEmpty);
        Assert.True(postings.GetPayload(places.Count).IsEmpty);
    }

    private static void RequireFinished(ref PostingsEnum postings)
    {
        Assert.True(postings.IsExhausted);
        Assert.Equal(1, postings.Freq);
        Assert.True(postings.GetCurrentPositions().IsEmpty);
        Assert.True(postings.GetPayload(0).IsEmpty);
    }

    #endregion

    #region Merging

    private static readonly (int Id, string Text)[] First =
        [(0, "blue|a red blue|bcd blue"), (1, "blue|e"), (2, "red|f blue|g red blue|hh"), (3, "red red"), (4, "blue|i blue|j blue|k")];

    private static readonly (int Id, string Text)[] Second =
        [(5, "red blue|z blue|yy"), (6, "blue blue red|x"), (7, "blue|w red|v blue|uuu red|t blue")];

    [Theory(DisplayName = "Payloads: Merging keeps every position and payload")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Merge_KeepsPositionsAndPayloads(bool firstStores, bool secondStores)
    {
        string path = Path.Combine(fixture.Path, $"merge-{firstStores}-{secondStores}");
        using var directory = new MMapDirectory(path);
        WriteSegment(directory, firstStores, FieldIndexOptions.DocsAndFreqsAndPositions, First);
        WriteSegment(directory, secondStores, FieldIndexOptions.DocsAndFreqsAndPositions, Second);
        var expected = Expected(First, firstStores).Concat(Expected(Second, secondStores)).ToList();
        Assert.Equal(expected, Read(directory, segments: 2));

        // A deleted document's positions have to be stepped over.
        using (var writer = new IndexWriter(directory, Config(secondStores)))
        {
            writer.DeleteDocuments(new TermQuery("id", "2"));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        Assert.Equal(expected.Where(static line => !line.StartsWith("2 ", StringComparison.Ordinal)), Read(directory, segments: 1));
        var check = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true });
        Assert.True(check.IsHealthy, string.Join(Environment.NewLine, check.Issues));
    }

    [Theory(DisplayName = "Payloads: Merging with a segment that stored no positions keeps those of the other")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Merge_WithoutPositionsInOneSegment_KeepsTheOthers(bool withoutFirst, bool payloads)
    {
        string path = Path.Combine(fixture.Path, $"mixed-{withoutFirst}-{payloads}");
        using var directory = new MMapDirectory(path);
        WriteSegment(directory, payloads, withoutFirst ? FieldIndexOptions.DocsAndFreqs : FieldIndexOptions.DocsAndFreqsAndPositions, First);
        WriteSegment(directory, payloads, withoutFirst ? FieldIndexOptions.DocsAndFreqsAndPositions : FieldIndexOptions.DocsAndFreqs, Second);
        var before = Read(directory, segments: 2);
        Assert.Equal((withoutFirst ? Second : First).Length, before.Where(static line => line.Contains('@', StringComparison.Ordinal)).Select(static line => line[..1]).Distinct().Count());

        using (var writer = new IndexWriter(directory, Config(payloads)))
        {
            writer.ForceMerge(1);
            writer.Commit();
        }

        Assert.Equal(before, Read(directory, segments: 1));
    }

    private static IEnumerable<string> Expected((int Id, string Text)[] documents, bool payloads)
        => from document in documents
           from word in new[] { "blue", "red" }
           let places = Places(document.Text, word)
           where places.Count > 0
           select Describe(document.Id, word, places.Count, places.Select(place => (place.Position, payloads ? place.Payload : "")));

    private static List<string> Read(MMapDirectory directory, int segments)
    {
        using var searcher = new IndexSearcher(directory);
        var readers = searcher.GetSegmentReaders();
        Assert.Equal(segments, readers.Count);
        var found = new List<(int Id, string Word, string Line)>();
        foreach (var reader in readers)
        {
            foreach (string word in new[] { "blue", "red" })
            {
                using var postings = reader.GetPostingsEnumWithPositions("body\0" + word);
                while (postings.MoveNext())
                {
                    int id = int.Parse(reader.GetStoredFields(postings.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture);
                    var places = new List<(int, string)>();
                    foreach (int position in postings.GetCurrentPositions())
                        places.Add((position, System.Text.Encoding.ASCII.GetString(postings.GetPayload(places.Count))));
                    found.Add((id, word, Describe(id, word, postings.Freq, places)));
                }
            }
        }

        return [.. found.OrderBy(static entry => entry.Id).ThenBy(static entry => entry.Word, StringComparer.Ordinal).Select(static entry => entry.Line)];
    }

    private static string Describe(int id, string word, int frequency, IEnumerable<(int Position, string Payload)> places)
        => $"{id} {word} {frequency}:{string.Concat(places.Select(static place => $" @{place.Position}{place.Payload}"))}";

    private static void WriteSegment(MMapDirectory directory, bool payloads, FieldIndexOptions options, (int Id, string Text)[] documents)
    {
        using var writer = new IndexWriter(directory, Config(payloads));
        foreach (var (id, text) in documents)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            document.Add(new TextField("body", text, stored: false, boost: 1.0f, indexOptions: options));
            writer.AddDocument(document);
        }

        writer.Commit();
    }

    private static IndexWriterConfig Config(bool payloads)
        => new() { DefaultAnalyser = new MarkedAnalyser(), StorePayloads = payloads, MergeThreshold = 100 };

    #endregion

    private static List<(int Position, string Payload)> Places(string text, string word)
        => [.. text.Split(' ').Select(static (token, position) => (Parts: token.Split('|'), Position: position))
            .Where(token => token.Parts[0] == word).Select(static token => (token.Position, token.Parts.Length > 1 ? token.Parts[1] : ""))];

    /// <summary>Splits at spaces. In <c>word|mark</c> the mark becomes the payload.</summary>
    private sealed class MarkedAnalyser : IThreadLocalAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            int offset = 0;
            foreach (string token in input.ToString().Split(' '))
            {
                string[] parts = token.Split('|');
                sink.Add(parts[0].AsSpan(), offset, offset + token.Length, positionIncrement: 1,
                    payload: parts.Length > 1 ? System.Text.Encoding.ASCII.GetBytes(parts[1]) : null);
                offset += token.Length + 1;
            }
        }

        public IAnalyser CreateThreadLocalAnalyser() => new MarkedAnalyser();
    }
}

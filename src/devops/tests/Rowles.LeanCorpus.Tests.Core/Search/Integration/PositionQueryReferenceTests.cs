using System.Globalization;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Checks phrase, span and interval queries against the positions of every word, tried in every combination.
/// The text has gaps and words that share a position, as removed stop words and synonyms leave behind.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class PositionQueryReferenceTests : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 240;
    private static readonly string[] Words = ["ash", "bay", "elm", "fir", "oak"];
    private static readonly int[] Distances = [0, 0, 1, 2, 4, 9, int.MaxValue];

    private static readonly (Query Query, Func<string, bool> Matches)[] Patterns =
    [
        (new PrefixQuery("body", "a"), static word => word == "ash"),
        (new WildcardQuery("body", "?a*"), static word => word is "bay" or "oak"),
        (new FuzzyQuery("body", "oat", 1), static word => word == "oak"),
        (new RegexpQuery("body", "e.m|f.*"), static word => word is "elm" or "fir"),
        (new TermRangeQuery("body", "bay", "fir", includeLower: false, includeUpper: true), static word => word is "elm" or "fir"),
    ];

    private readonly TestDirectoryFixture _fixture;

    public PositionQueryReferenceTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Positions: Span queries match every combination of positions")]
    [InlineData(1)]
    [InlineData(4)]
    public void SpanQueries_MatchTheReference(int segments)
    {
        using var index = new PositionIndex(_fixture, segments);
        var random = new Random(31); // NOSONAR: S2245, repeatable test queries.
        for (int i = 0; i < 500; i++)
        {
            SpanQuery query = RandomSpan(random, depth: i % 3 + 1);
            query.Boost = i % 4 == 0 ? 2.5f : 1f;
            index.Check(query, Describe(query), document => SpanScore(index, query, document));
        }

        index.RequireNothingWrong();
    }

    [Fact(DisplayName = "Positions: A searcher closes after a phrase search met damaged positions")]
    public async Task PhraseQuery_DamagedPositions_SearcherCloses()
    {
        string path = Path.Combine(_fixture.Path, $"damaged_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = false }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", string.Concat(Enumerable.Repeat("ash oak ", 3_000))));
            writer.AddDocument(document);
            writer.Commit();
        }

        // Each word is two positions after the one before, so the last long run of twos belongs to "oak".
        string file = Assert.Single(Directory.GetFiles(path, "*.pos"));
        byte[] bytes = File.ReadAllBytes(file);
        int run = bytes.AsSpan().LastIndexOf(Enumerable.Repeat((byte)2, 1_000).ToArray());
        Assert.True(run > 0);

        // Opening checks the file, so the damage has to come afterwards.
        var searcher = new IndexSearcher(directory);
        using (var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            RandomAccess.Write(handle, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, run);
        Assert.Throws<InvalidDataException>(() => searcher.Search(new PhraseQuery("body", "ash", "oak"), 10, CancellationToken.None));
        await Task.Run(searcher.Dispose, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
    }

    [Theory(DisplayName = "Positions: A near query with alternatives needs little memory for a long document")]
    [InlineData(true)]
    [InlineData(false)]
    public void NearQuery_LongRepetitiveDocument(bool inOrder)
    {
        string path = Path.Combine(_fixture.Path, $"repetitive_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", string.Join(' ', Enumerable.Repeat("oak", 3_000)) + " elm"));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        SpanQuery Oak() => new SpanOrQuery(new SpanTermQuery("body", "oak"), new SpanTermQuery("body", "ash"));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(1, searcher.Search(new SpanNearQuery([Oak(), Oak(), Oak()], int.MaxValue, inOrder), 1).TotalHits);
        Assert.Equal(1, searcher.Search(new SpanNearQuery([Oak(), Oak(), new SpanTermQuery("body", "elm")], 5, inOrder), 1).TotalHits);
        Assert.Equal(inOrder ? 0 : 1, searcher.Search(new SpanNearQuery([new SpanTermQuery("body", "elm"), Oak(), Oak()], int.MaxValue, inOrder), 1).TotalHits);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 20_000_000, $"The searches allocated {allocated:N0} bytes.");
    }

    [Theory(DisplayName = "Positions: Interval queries match every combination of positions")]
    [InlineData(1)]
    [InlineData(4)]
    public void IntervalQueries_MatchTheReference(int segments)
    {
        using var index = new PositionIndex(_fixture, segments);
        var random = new Random(32); // NOSONAR: S2245, repeatable test queries.
        for (int i = 0; i < 400; i++)
        {
            IntervalsSource source = RandomSource(random, depth: i % 3 + 1);
            var query = new IntervalsQuery(source) { Boost = i % 4 == 0 ? 2.5f : 1f };
            index.Check(query, Describe(source), document => Places(source, document).Count == 0 ? null : query.Boost * document.Boost);
        }

        index.RequireNothingWrong();
    }

    [Theory(DisplayName = "Positions: Phrase queries match and score by the phrase rules")]
    [InlineData(1)]
    [InlineData(4)]
    public void PhraseQueries_MatchTheReference(int segments)
    {
        using var index = new PositionIndex(_fixture, segments);
        var random = new Random(33); // NOSONAR: S2245, repeatable test queries.
        for (int i = 0; i < 500; i++)
        {
            string[] words = Pick(random, random.Next(1, 5));
            int[] positions = RandomPositions(random, words.Length);
            var query = new PhraseQuery("body", words, positions, random.Next(2) == 0 ? 0 : random.Next(1, 7)) { Boost = i % 4 == 0 ? 2.5f : 1f };
            index.Check(query, $"[{string.Join(' ', words)}] at [{string.Join(' ', positions)}] slop {query.Slop}", document =>
            {
                double frequency = PhraseFrequency([.. words.Select(document.Positions)], positions, query.Slop);
                return frequency <= 0 ? null : query.Boost * document.Boost * words.Sum(word => index.Score(word, frequency, document));
            });
        }

        index.RequireNothingWrong();
    }

    [Theory(DisplayName = "Positions: Phrases with alternatives match every combination of positions")]
    [InlineData(1)]
    [InlineData(4)]
    public void MultiPhraseQueries_MatchTheReference(int segments)
    {
        using var index = new PositionIndex(_fixture, segments);
        var random = new Random(34); // NOSONAR: S2245, repeatable test queries.
        for (int i = 0; i < 400; i++)
        {
            string[][] groups = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => Pick(random, random.Next(1, 4)))];
            int[] positions = RandomPositions(random, groups.Length);
            var query = new MultiPhraseQuery("body", groups, positions, random.Next(2) == 0 ? 0 : random.Next(1, 7)) { Boost = i % 4 == 0 ? 2.5f : 1f };
            index.Check(query, $"{string.Join(' ', groups.Select(static group => $"({string.Join('|', group)})"))} at [{string.Join(' ', positions)}] slop {query.Slop}",
                document => Follows([.. groups.Select(group => group.SelectMany(document.Positions).Distinct().ToArray())], positions, query.Slop) ? query.Boost * document.Boost : null);
        }

        index.RequireNothingWrong();
    }

    #region Random queries

    private static string[] Pick(Random random, int count) => [.. Enumerable.Range(0, count).Select(_ => Words[random.Next(Words.Length)])];

    private static int[] RandomPositions(Random random, int count)
    {
        var positions = new int[count];
        for (int i = 1; i < count; i++)
            positions[i] = positions[i - 1] + new[] { 0, 1, 1, 1, 1, 1, 2, 2 }[random.Next(8)];
        return positions;
    }

    private static SpanQuery RandomSpan(Random random, int depth)
    {
        if (depth == 0)
        {
            return random.Next(12) switch
            {
                0 => new SpanMultiTermQueryWrapper(Patterns[random.Next(Patterns.Length)].Query),
                1 => new FieldMaskingSpanQuery(new SpanTermQuery("other", Words[random.Next(Words.Length)]), "body"),
                _ => new SpanTermQuery("body", Words[random.Next(Words.Length)]),
            };
        }

        SpanQuery[] several = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => RandomSpan(random, random.Next(depth)))];
        return random.Next(12) switch
        {
            < 5 => new SpanNearQuery(several, Distances[random.Next(Distances.Length)], inOrder: random.Next(2) == 0),
            5 or 6 => new SpanOrQuery(several),
            7 or 8 => new SpanNotQuery(RandomSpan(random, depth - 1), RandomSpan(random, random.Next(depth))),
            9 => new SpanFirstQuery(RandomSpan(random, depth - 1), random.Next(0, 7)),
            10 => new SpanContainingQuery(RandomSpan(random, depth - 1), RandomSpan(random, random.Next(depth))),
            _ => new SpanWithinQuery(RandomSpan(random, random.Next(depth)), RandomSpan(random, depth - 1)),
        };
    }

    private static IntervalsSource RandomSource(Random random, int depth)
    {
        if (depth == 0)
            return random.Next(3) == 0 ? new IntervalsPhraseSource("body", Pick(random, random.Next(1, 4))) : new IntervalsTermSource("body", Words[random.Next(Words.Length)]);
        IntervalsSource[] several = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => RandomSource(random, random.Next(depth)))];
        return random.Next(8) switch
        {
            0 or 1 => new IntervalsOrderedSource(Distances[random.Next(Distances.Length)], several),
            2 or 3 => new IntervalsUnorderedSource(Distances[random.Next(Distances.Length)], several),
            4 => new IntervalsOrSource(several),
            5 => new IntervalsContainingSource(RandomSource(random, depth - 1), RandomSource(random, random.Next(depth))),
            6 => new IntervalsContainedBySource(RandomSource(random, random.Next(depth)), RandomSource(random, depth - 1)),
            _ => new IntervalsNotContainingSource(RandomSource(random, depth - 1), RandomSource(random, random.Next(depth))),
        };
    }

    private static string Describe(SpanQuery query) => query switch
    {
        SpanTermQuery term => term.Term,
        SpanMultiTermQueryWrapper several => several.Match.GetType().Name,
        FieldMaskingSpanQuery masked => $"other:{Describe(masked.MaskedQuery)}",
        SpanNearQuery near => $"near{(near.InOrder ? "" : "Unordered")}{near.Slop}({string.Join(' ', near.Clauses.Select(Describe))})",
        SpanOrQuery or => $"or({string.Join(' ', or.Clauses.Select(Describe))})",
        SpanNotQuery not => $"not({Describe(not.Include)}, {Describe(not.Exclude)})",
        SpanFirstQuery first => $"first{first.End}({Describe(first.Match)})",
        SpanContainingQuery containing => $"containing({Describe(containing.Big)}, {Describe(containing.Little)})",
        SpanWithinQuery within => $"within({Describe(within.Little)}, {Describe(within.Big)})",
        _ => throw new NotSupportedException(),
    };

    private static string Describe(IntervalsSource source) => source switch
    {
        IntervalsTermSource term => term.Term,
        IntervalsPhraseSource phrase => $"\"{string.Join(' ', phrase.Terms)}\"",
        IntervalsOrderedSource ordered => $"ordered{ordered.MaxGaps}({string.Join(' ', ordered.Sources.Select(Describe))})",
        IntervalsUnorderedSource unordered => $"unordered{unordered.MaxGaps}({string.Join(' ', unordered.Sources.Select(Describe))})",
        IntervalsOrSource or => $"or({string.Join(' ', or.Sources.Select(Describe))})",
        IntervalsContainingSource containing => $"containing({Describe(containing.Outer)}, {Describe(containing.Inner)})",
        IntervalsContainedBySource contained => $"containedBy({Describe(contained.Inner)}, {Describe(contained.Outer)})",
        IntervalsNotContainingSource not => $"notContaining({Describe(not.Outer)}, {Describe(not.Inner)})",
        _ => throw new NotSupportedException(),
    };

    #endregion

    #region Reference

    /// <summary>The positions that one match covers: <paramref name="End"/> is the position after its last word.</summary>
    private readonly record struct Place(int Start, int End);

    private static HashSet<Place> Places(SpanQuery query, ReferenceDocument document) => query switch
    {
        SpanTermQuery term => Places(term.Term, document),
        SpanMultiTermQueryWrapper several => [.. Words.Where(Patterns.Single(pattern => ReferenceEquals(pattern.Query, several.Match)).Matches).SelectMany(word => Places(word, document))],
        FieldMaskingSpanQuery { MaskedQuery: SpanTermQuery term } => [.. document.Other.Where(item => item.Word == term.Term).Select(static item => new Place(item.Position, item.Position + 1))],
        SpanNearQuery near => Near([.. near.Clauses.Select(clause => Places(clause, document))], near.Slop, near.InOrder),
        SpanOrQuery or => [.. or.Clauses.SelectMany(clause => Places(clause, document))],
        SpanNotQuery not => Where(Places(not.Include, document), Places(not.Exclude, document), static (place, excluded) => !excluded.Any(other => other.Start < place.End && place.Start < other.End)),
        SpanFirstQuery first => [.. Places(first.Match, document).Where(place => place.End <= first.End)],
        SpanContainingQuery containing => Where(Places(containing.Big, document), Places(containing.Little, document), static (big, little) => little.Any(other => Contains(big, other))),
        SpanWithinQuery within => Where(Places(within.Little, document), Places(within.Big, document), static (little, big) => big.Any(other => Contains(other, little))),
        _ => throw new NotSupportedException(),
    };

    private static HashSet<Place> Places(IntervalsSource source, ReferenceDocument document) => source switch
    {
        IntervalsTermSource term => Places(term.Term, document),
        IntervalsPhraseSource phrase => Near([.. phrase.Terms.Select(term => Places(term, document))], 0, inOrder: true),
        IntervalsOrderedSource ordered => Near([.. ordered.Sources.Select(child => Places(child, document))], ordered.MaxGaps, inOrder: true),
        IntervalsUnorderedSource unordered => Near([.. unordered.Sources.Select(child => Places(child, document))], unordered.MaxGaps, inOrder: false),
        IntervalsOrSource or => [.. or.Sources.SelectMany(child => Places(child, document))],
        IntervalsContainingSource containing => Where(Places(containing.Outer, document), Places(containing.Inner, document), static (outer, inner) => inner.Any(other => Contains(outer, other))),
        IntervalsContainedBySource contained => Where(Places(contained.Inner, document), Places(contained.Outer, document), static (inner, outer) => outer.Any(other => Contains(other, inner))),
        IntervalsNotContainingSource not => Where(Places(not.Outer, document), Places(not.Inner, document), static (outer, inner) => !inner.Any(other => Contains(outer, other))),
        _ => throw new NotSupportedException(),
    };

    private static HashSet<Place> Places(string word, ReferenceDocument document) => [.. document.Positions(word).Select(static position => new Place(position, position + 1))];

    private static HashSet<Place> Where(HashSet<Place> places, HashSet<Place> others, Func<Place, HashSet<Place>, bool> keep) => [.. places.Where(place => keep(place, others))];

    private static bool Contains(Place outer, Place inner) => outer.Start <= inner.Start && inner.End <= outer.End;

    /// <summary>One place from every clause, with at most <paramref name="slop"/> positions in the match that belong to none of them.</summary>
    private static HashSet<Place> Near(HashSet<Place>[] clauses, int slop, bool inOrder)
    {
        var found = new HashSet<Place>();
        if (clauses.Length != 0)
            Choose([]);
        return found;

        void Choose(Place[] chosen)
        {
            if (chosen.Length == clauses.Length)
            {
                var match = new Place(chosen.Min(static place => place.Start), chosen.Max(static place => place.End));
                if ((long)match.End - match.Start - chosen.Sum(static place => (long)place.End - place.Start) <= slop)
                    found.Add(match);
                return;
            }

            foreach (var place in clauses[chosen.Length].Where(place => !inOrder || chosen.Length == 0 || place.Start >= chosen[^1].End))
                Choose([.. chosen, place]);
        }
    }

    private static double? SpanScore(PositionIndex index, SpanQuery query, ReferenceDocument document)
    {
        if (Places(query, document).Count == 0)
            return null;

        // Only simple queries score by their words. The others score the same for every match.
        var near = query as SpanNearQuery;
        if (query is SpanNotQuery { Include: SpanNearQuery included, Exclude: SpanTermQuery or SpanOrQuery } not
            && (not.Exclude is not SpanOrQuery or || or.Clauses.All(static clause => clause is SpanTermQuery)))
            near = included;
        double score = 1;
        if (near is not null && near.Clauses.All(static clause => clause is SpanTermQuery))
            score = near.Clauses.Cast<SpanTermQuery>().Sum(term => index.Score(term.Term, document.Count(term.Term), document));
        else if (query is SpanOrQuery either && either.Clauses.All(static clause => clause is SpanTermQuery))
            score = either.Clauses.Cast<SpanTermQuery>().Where(term => document.Positions(term.Term).Length > 0).Sum(term => index.Score(term.Term, document.Count(term.Term), document));
        return score * query.Boost * (document.Text.Length == 0 ? 1 : document.Boost);
    }

    /// <summary>Slots in order, or at the same position, that are at most <paramref name="slop"/> away from the asked distances in total.</summary>
    private static bool Follows(int[][] slots, int[] asked, int slop, int slot = 0, int previous = 0, long moved = 0)
        => moved <= slop && (slot == slots.Length || slots[slot].Any(position => (slot == 0 || position >= previous)
            && Follows(slots, asked, slop, slot + 1, position, slot == 0 ? 0 : moved + Math.Abs((long)position - previous - (asked[slot] - asked[slot - 1])))));

    /// <summary>The phrase frequency that ADR044 describes. Every word needs a position of its own.</summary>
    private static double PhraseFrequency(int[][] slots, int[] asked, int slop)
    {
        if (slots.Any(static slot => slot.Length == 0))
            return 0;
        if (slop == 0)
            return asked.Distinct().Count() != asked.Length ? 0 : slots[0].Count(start => Enumerable.Range(0, slots.Length).All(slot => slots[slot].Contains(start + asked[slot] - asked[0])));
        if (slots.Length == 1)
            return slots[0].Length;

        var next = new int[slots.Length];
        double frequency = 0;
        bool more = Separate();
        while (more)
        {
            int[] order = [.. Enumerable.Range(0, slots.Length).OrderBy(Offset).ThenBy(slot => asked[slot])];
            int smallest = order[0], limit = Offset(order[1]);
            int length = int.MaxValue;
            while (more && Offset(smallest) <= limit)
            {
                length = Math.Min(length, order.Max(Offset) - Offset(smallest));
                next[smallest]++;
                more = Separate();
            }

            if (length <= slop)
                frequency += 1 / (length + 1d);
        }

        return frequency;

        int Offset(int slot) => slots[slot][next[slot]] - asked[slot];

        // Two slots can't use the same position: the later one moves on. False when a slot has no position left.
        bool Separate()
        {
            while (next.Zip(slots).All(static pair => pair.First < pair.Second.Length))
            {
                int clash = Enumerable.Range(0, slots.Length).Where(slot => Enumerable.Range(0, slot).Any(other => slots[slot][next[slot]] == slots[other][next[other]])).DefaultIfEmpty(-1).Max();
                if (clash < 0)
                    return true;
                next[clash]++;
            }

            return false;
        }
    }

    private sealed record ReferenceDocument(int Id, (string Word, int Position)[] Text, (string Word, int Position)[] Other, float Boost)
    {
        public bool Deleted => Id % 11 == 5;
        public int Count(string word) => Text.Count(item => item.Word == word);
        public int[] Positions(string word) => [.. Text.Where(item => item.Word == word).Select(static item => item.Position).Distinct()];
    }

    /// <summary>Splits text such as "ash@1 bay@0" into words, each so many positions after the one before.</summary>
    private sealed class PlacedWordsAnalyser : IThreadLocalAnalyser
    {
        public IAnalyser CreateThreadLocalAnalyser() => new PlacedWordsAnalyser();

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            foreach (var range in input.Split(' '))
            {
                var token = input[range];
                int split = token.IndexOf('@');
                if (split > 0)
                    sink.Add(token[..split], range.Start.Value, range.Start.Value + split, positionIncrement: int.Parse(token[(split + 1)..], CultureInfo.InvariantCulture));
            }
        }
    }

    private sealed class PositionIndex : IDisposable
    {
        private readonly List<ReferenceDocument> _documents = [];
        private readonly MMapDirectory _directory;
        private readonly IndexSearcher _searcher;
        private readonly double _averageLength;
        private readonly List<string> _wrong = [];

        public PositionIndex(TestDirectoryFixture fixture, int segments)
        {
            var random = new Random(40 + segments); // NOSONAR: S2245, repeatable test documents.
            string path = Path.Combine(fixture.Path, $"positions_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            _directory = new MMapDirectory(path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { DefaultAnalyser = new PlacedWordsAnalyser(), MergePolicy = NoMergePolicy.Instance }))
            {
                for (int id = 0; id < DocumentCount; id++)
                {
                    string body = Text(random, out var words), other = Text(random, out var otherWords);
                    var document = new ReferenceDocument(id, words, otherWords, new[] { 1f, 1f, 0.5f, 4f }[random.Next(4)]);
                    _documents.Add(document);
                    var indexed = new LeanDocument();
                    indexed.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture)));
                    if (body.Length != 0)
                        indexed.Add(new TextField("body", body, stored: false, document.Boost));
                    if (other.Length != 0)
                        indexed.Add(new TextField("other", other));
                    writer.AddDocument(indexed);
                    if ((id + 1) % (DocumentCount / segments) == 0)
                        writer.Commit();
                }

                foreach (var document in _documents.Where(static document => document.Deleted))
                    writer.DeleteDocuments(new TermQuery("id", document.Id.ToString(CultureInfo.InvariantCulture)));
                writer.Commit();
            }

            _averageLength = _documents.Where(static document => !document.Deleted && document.Text.Length > 0).Average(static document => document.Text.Length);
            _searcher = new IndexSearcher(_directory);
            Assert.Equal(segments, _searcher.GetSegmentReaders().Count);
        }

        private static string Text(Random random, out (string Word, int Position)[] words)
        {
            int position = 0;
            int[] steps = [.. Enumerable.Range(0, random.Next(0, 11)).Select(i => i == 0 ? 1 : new[] { 0, 1, 1, 1, 1, 1, 1, 2, 4 }[random.Next(9)])];
            words = [.. steps.Select((step, i) => (Words[random.Next(Words.Length)], position += i == 0 ? 0 : step))];
            return string.Join(' ', words.Zip(steps, static (item, step) => $"{item.Word}@{step}"));
        }

        /// <summary>Reports every query that gave a wrong answer, and what was wrong with the first few.</summary>
        public void RequireNothingWrong() => Assert.True(_wrong.Count == 0, $"{_wrong.Count} wrong answers:\n{string.Join('\n', _wrong.OrderBy(static text => text.Length).Take(8))}");

        public void Dispose()
        {
            _searcher.Dispose();
            _directory.Dispose();
        }

        public double Score(string word, double frequency, ReferenceDocument document)
        {
            // Deleted documents still count towards how common a word is until they are merged away.
            int common = _documents.Count(other => other.Text.Any(item => item.Word == word));
            return Math.Log(1 + (DocumentCount - common + 0.5) / (common + 0.5)) * frequency * 2.2 / (frequency + 1.2 * (0.25 + 0.75 * document.Text.Length / _averageLength));
        }

        /// <summary>Checks that the matches, their number, their scores and their order are those of <paramref name="score"/>, alone and as a clause.</summary>
        public void Check(Query query, string name, Func<ReferenceDocument, double?> score)
        {
            var expected = _documents.Where(static document => !document.Deleted).Select(document => (document.Id, Score: score(document)))
                .Where(static pair => pair.Score is not null).ToDictionary(static pair => pair.Id, static pair => pair.Score!.Value);
            foreach (var asked in new[] { query, new BooleanQuery.Builder().Add(query, Occur.Must).Build() })
            {
                var results = _searcher.Search(asked, DocumentCount, TestContext.Current.CancellationToken);
                var found = results.ScoreDocs.Select(static hit => hit.DocId).Order().ToArray();
                if (!found.SequenceEqual(expected.Keys.Order()))
                    _wrong.Add($"{name}, asked as {asked.GetType().Name}: missing [{string.Join(' ', expected.Keys.Except(found).Take(3).Select(Show))}], unwanted [{string.Join(' ', found.Except(expected.Keys).Take(3).Select(Show))}]");
                else if (results.TotalHits != expected.Count)
                    _wrong.Add($"{name} counted {results.TotalHits} instead of {expected.Count}");
                else if (results.ScoreDocs.FirstOrDefault(hit => Math.Abs(hit.Score - expected[hit.DocId]) > 2e-5 * Math.Max(1, expected[hit.DocId])) is { Score: not 0 } wrong)
                    _wrong.Add($"{name} scored {Show(wrong.DocId)} {wrong.Score} instead of {expected[wrong.DocId]}");
                else if (!results.ScoreDocs.SequenceEqual(results.ScoreDocs.OrderByDescending(static hit => hit.Score).ThenBy(static hit => hit.DocId)))
                    _wrong.Add($"{name} returned documents out of order");
                else if (!_searcher.Search(asked, 5, TestContext.Current.CancellationToken).ScoreDocs.SequenceEqual(results.ScoreDocs.Take(5)))
                    _wrong.Add($"{name} has another best five");
            }

            string Show(int id) => $"{id}:{string.Join(',', _documents[id].Text.Select(static item => $"{item.Word}{item.Position}"))}";
        }
    }

    #endregion
}

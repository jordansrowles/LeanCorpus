using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>
/// Searches for one word, for any of several words and for all of them score whole blocks of postings at once. The test knows what each
/// document contains, so it works out every score one document at a time and expects the same to the last bit.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class TermScoreOracleTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    /// <summary>A segment has more documents than are scored in one go (4,096), and an uneven rest.</summary>
    private const int DocumentsPerSegment = 5_003;

    private static readonly string[] s_words = ["oak", "ash", "elm", "beech", "yew", "fir", "holly", "edge", .. Enumerable.Range(0, 90).Select(static i => "rare" + i)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Clause(string Field, string Word, float Boost, bool Required);

    private sealed record Entry(Dictionary<string, int> Body, int BodyLength, Dictionary<string, int> Title, int TitleLength, float Boost, int Year)
    {
        public bool Deleted { get; set; }

        public (int Frequency, int Length) Find(string field, string word)
            => field == "body" ? (Body.GetValueOrDefault(word), BodyLength) : (Title.GetValueOrDefault(word), TitleLength);
    }

    [Theory(DisplayName = "Term Scores: Words that are required or optional give the scores worked out document by document")]
    [InlineData(1, false, false)]
    [InlineData(2, true, false)]
    [InlineData(3, false, true)]
    [InlineData(4, true, true)]
    public void Search_GivesTheWorkedOutScores(int seed, bool deletions, bool fieldBoosts)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        using var directory = new MMapDirectory(System.IO.Path.Combine(fixture.Path, "term_scores_" + seed));
        var entries = Build(directory, random, deletions, fieldBoosts);
        for (int round = 0; round < 120; round++)
        {
            Ct.ThrowIfCancellationRequested();
            var similarity = Similarity(random);
            var config = new IndexSearcherConfig
            {
                Similarity = similarity,
                PerFieldSimilarities = random.Next(4) == 0
                    ? new Dictionary<string, ISimilarity>(StringComparer.Ordinal) { ["title"] = Similarity(random) }
                    : null,
                EnableBlockMaxWand = random.Next(4) == 0,
                ParallelSearch = random.Next(2) == 0,
            };
            using var searcher = new IndexSearcher(directory, config);
            var (query, clauses, minimum, excluded, years) = Query(random, round);
            var expected = Expected(searcher.Stats, config, entries, clauses, minimum, excluded, years, query is TermQuery);
            int limit = random.Next(3) switch { 0 => 1, 1 => 10, _ => entries.Count };
            string description = $"seed {seed}, round {round}, {similarity.GetType().Name}, first {limit}, {string.Join(", ", clauses)}";

            Assert.True(expected.Count == searcher.Count(query), description);
            var found = searcher.Search(query, limit, Ct);
            Assert.True(expected.Count == found.TotalHits, $"{description}: {found.TotalHits} hits instead of {expected.Count}");
            var first = expected.OrderByDescending(static hit => hit.Score).ThenBy(static hit => hit.Document).Take(limit);
            Assert.True(first.SequenceEqual(found.ScoreDocs.ToArray().Select(static hit => (hit.DocId, hit.Score))), description);
        }
    }

    #region What to expect

    private static List<(int Document, float Score)> Expected(IndexStats stats, IndexSearcherConfig config, List<Entry> entries,
        List<Clause> clauses, int minimum, string? excluded, (int From, int To)? years, bool alone)
    {
        var factors = new List<(ISimilarity Similarity, float F1, float F2, float F3)>();
        // Required words are added first, and both kinds in the order of the query.
        clauses = [.. clauses.Where(static clause => clause.Required), .. clauses.Where(static clause => !clause.Required)];
        int required = clauses.Count(static clause => clause.Required);
        if (required == 0)
            minimum = Math.Max(minimum, 1);
        foreach (var (field, word, _, _) in clauses)
        {
            var similarity = config.PerFieldSimilarities?.GetValueOrDefault(field) ?? config.Similarity;
            int documents = entries.Count(entry => entry.Find(field, word).Frequency > 0);
            long occurrences = similarity.RequiresCollectionStatistics ? entries.Sum(entry => (long)entry.Find(field, word).Frequency) : 0;
            long total = similarity.RequiresCollectionStatistics ? stats.GetFieldLengthSum(field) : 0;
            var (f1, f2, f3) = similarity.PrecomputeLmFactors(entries.Count, documents, stats.GetAvgFieldLength(field), occurrences, total);
            factors.Add((similarity, f1, f2, f3));
        }

        var expected = new List<(int, float)>();
        for (int document = 0; document < entries.Count; document++)
        {
            var entry = entries[document];
            if (entry.Deleted || excluded is not null && entry.Body.ContainsKey(excluded)
                || years is { } range && entry.Year >= range.From && entry.Year <= range.To)
                continue;
            float score = 0f;
            int matches = 0, requiredMatches = 0;
            for (int i = 0; i < clauses.Count; i++)
            {
                var (field, word, boost, isRequired) = clauses[i];
                var (frequency, length) = entry.Find(field, word);
                if (frequency == 0)
                    continue;
                if (isRequired)
                    requiredMatches++;
                else
                    matches++;
                var (similarity, f1, f2, f3) = factors[i];
                float one = similarity.ScoreLmPrecomputed(f1, f2, f3, frequency, length);
                // The order of multiplying decides the last bit.
                score += alone ? one * boost * entry.Boost : boost * (one * entry.Boost);
            }

            if (requiredMatches == required && matches >= minimum)
                expected.Add((document, score));
        }

        return expected;
    }

    #endregion

    #region Random queries and documents

    private static (Query Query, List<Clause> Clauses, int Minimum, string? Excluded, (int From, int To)? Years)
        Query(Random random, int round)
    {
        int count = (round % 6) switch { 0 => 1, 1 => 2, 2 => 3, 3 => random.Next(4, 12), 4 => 2, _ => random.Next(65, 97) };
        var clauses = new List<Clause>();
        // Half of the queries require one, two or three of their words, not always the first ones.
        int required = count > 1 && random.Next(2) == 0 ? random.Next(1, 4) : 0;
        for (int i = 0; i < count; i++)
        {
            string word = count > 12 ? s_words[i] : s_words[random.Next(random.Next(2) == 0 ? 3 : 12)];
            clauses.Add(new Clause(random.Next(4) == 0 ? "title" : "body", word, random.Next(3) == 0 ? 0.3f + random.NextSingle() : 1f, random.Next(count - i) < required));
            if (clauses[^1].Required)
                required--;
        }

        if (count == 1)
            return (Term(clauses[0]), clauses, 1, null, null);

        var builder = new BooleanQuery.Builder();
        foreach (var clause in clauses)
            builder.Add(Term(clause), clause.Required ? Occur.Must : Occur.Should);
        int minimum = random.Next(3) == 0 ? random.Next(2, 4) : 0;
        if (minimum > 0)
            builder.SetMinimumNumberShouldMatch(minimum);
        string? excluded = random.Next(3) == 0 ? s_words[random.Next(1, 7)] : null;
        if (excluded is not null)
            builder.Add(new TermQuery("body", excluded), Occur.MustNot);
        (int From, int To)? years = random.Next(3) == 0 ? (1_950, 1_990) : null;
        if (years is { } range)
            builder.Add(new RangeQuery("year", range.From, range.To), Occur.MustNot);
        // Finds nothing, but such a clause sends the query down the path for clauses of any kind.
        if (random.Next(3) == 0)
            builder.Add(new PrefixQuery("body", "zzz"), Occur.Should);
        return (builder.Build(), clauses, minimum, excluded, years);

        static TermQuery Term(Clause clause) => new(clause.Field, clause.Word) { Boost = clause.Boost };
    }

    private static ISimilarity Similarity(Random random) => random.Next(8) switch
    {
        0 => new Bm25PlusSimilarity(),
        1 => new Bm25LSimilarity(),
        2 => new DirichletSimilarity(),
        3 => new LMJelinekMercerSimilarity(),
        4 => new TfIdfSimilarity(),
        _ => Bm25Similarity.Instance,
    };

    private static List<Entry> Build(MMapDirectory directory, Random random, bool deletions, bool fieldBoosts)
    {
        var entries = new List<Entry>();
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance, IndexingConcurrency = 1, MaxBufferedDocs = 100_000, DurableCommits = false
        });
        for (int segment = 0; segment < 3; segment++)
        {
            int size = segment == 2 ? 150 : DocumentsPerSegment;
            for (int i = 0; i < size; i++)
            {
                var body = Words(random, i, out int bodyLength, out string bodyText);
                var title = Words(random, i, out int titleLength, out string titleText);
                float boost = fieldBoosts && random.Next(3) == 0 ? 0.5f + random.NextSingle() : 1f;
                int year = random.Next(1_900, 2_027);
                var document = new LeanDocument();
                document.Add(new StringField("id", entries.Count.ToString(CultureInfo.InvariantCulture)));
                document.Add(new TextField("body", bodyText, stored: false, boost));
                document.Add(new TextField("title", titleText, stored: false, boost));
                document.Add(new NumericField("year", year));
                writer.AddDocument(document);
                entries.Add(new Entry(body, bodyLength, title, titleLength, boost, year));
            }

            writer.Commit();
        }

        if (deletions)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                // The second segment loses a long run, the first single documents and the third none.
                if (i < DocumentsPerSegment ? random.Next(20) != 0 : i is < 6_000 or >= 6_700)
                    continue;
                entries[i].Deleted = true;
                writer.DeleteDocuments(new TermQuery("id", i.ToString(CultureInfo.InvariantCulture)));
            }

            writer.Commit();
        }

        return entries;
    }

    private static Dictionary<string, int> Words(Random random, int position, out int length, out string text)
    {
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < s_words.Length; i++)
        {
            bool has = s_words[i] switch
            {
                "oak" => random.Next(2) == 0,
                "ash" => random.Next(4) == 0,
                "elm" => random.Next(15) == 0,
                // Common, but not in the last documents.
                "beech" => position < 3_000,
                "yew" => random.Next(100) == 0,
                "fir" => position < 200,
                "holly" => position % 640 == 639,
                // On both sides of the first 4,096 documents.
                "edge" => position is >= 4_094 and < 4_099,
                _ => random.Next(400) == 0,
            };
            if (has)
                frequencies[s_words[i]] = random.Next(10) == 0 ? random.Next(1, 40) : random.Next(1, 4);
        }

        var words = frequencies.SelectMany(static pair => Enumerable.Repeat(pair.Key, pair.Value))
            .Concat(Enumerable.Repeat("moss", random.Next(1, 30))).ToArray();
        length = words.Length;
        text = string.Join(' ', words);
        return frequencies;
    }

    #endregion
}

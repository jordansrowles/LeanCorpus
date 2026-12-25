using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Compares each kind of query with answers worked out directly from the documents: which documents match, how many, and
/// the score of each. The index has several segments, deleted documents, field boosts and documents without some fields.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearchAnswerReferenceTests : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 260;
    private static readonly string[] Words =
        ["gable", "gables", "gabled", "galley", "gale", "marble", "market", "markets", "nation", "national", "stone", "stones", "tone", "zebra"];

    private readonly TestDirectoryFixture _fixture;

    public SearchAnswerReferenceTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<int, Model> Layouts => new() { { 1, Model.WordFrequency }, { 5, Model.WordFrequency }, { 1, Model.Language }, { 5, Model.Language }, { 1, Model.OnePerField }, { 5, Model.OnePerField } };

    /// <summary>How words are scored: one of two ways for every field, or the first for titles and the second for everything else.</summary>
    public enum Model { WordFrequency, Language, OnePerField }

    [Theory(DisplayName = "Search answers: Queries for words match the reference")]
    [MemberData(nameof(Layouts))]
    public void WordQueries_MatchTheReference(int segments, Model model)
    {
        using var index = new ReferenceIndex(_fixture, segments, model);
        foreach (float boost in new[] { 1f, 0.25f, 3f })
        {
            foreach (string field in new[] { "title", "body" })
            {
                foreach (string word in Words.Append("absent"))
                    index.Check(new TermQuery(field, word) { Boost = boost }, doc => index.Score(doc, field, term => term == word, boost));
                foreach (string prefix in new[] { "g", "ga", "gab", "gable", "nation", "x" })
                    index.Check(new PrefixQuery(field, prefix) { Boost = boost }, doc => index.Score(doc, field, term => term.StartsWith(prefix, StringComparison.Ordinal), boost));
                foreach (string pattern in new[] { "ga*", "*one*", "g?ble*", "ma*et", "mar?et", "?tone", "*", "x*y" })
                    index.Check(new WildcardQuery(field, pattern) { Boost = boost }, doc => index.Score(doc, field, Whole(Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".")), boost));
                foreach (string pattern in new[] { ".*one.*", ".*gable.*", "gab.*", "m[ae]r.*", "(ga|na).*", "g", ".*s", "stones?", ".*absent.*", "zz.*" })
                    index.Check(new RegexpQuery(field, pattern) { Boost = boost }, doc => index.Score(doc, field, Whole(pattern), boost));
                foreach (string word in new[] { "gable", "tones", "nations", "xxxxx" })
                {
                    for (int edits = 0; edits <= 2; edits++)
                    {
                        int maximum = edits;
                        index.Check(new FuzzyQuery(field, word, maximum) { Boost = boost }, doc => index.Score(doc, field, term => Distance(term, word) <= maximum, term => boost * (1 - Distance(term, word) / (maximum + 1f))));
                    }
                }

                foreach (var (lower, upper) in new (string?, string?)[] { ("gable", "market"), ("gale", "gale"), (null, "marble"), ("nation", null), (null, null), ("h", "l") })
                {
                    foreach (var (includeLower, includeUpper) in new[] { (true, true), (true, false), (false, true), (false, false) })
                        index.Check(new TermRangeQuery(field, lower, upper, includeLower, includeUpper) { Boost = boost }, doc => index.Score(doc, field, term => Between(term, lower, upper, includeLower, includeUpper), boost));
                }
            }
        }
    }

    [Theory(DisplayName = "Search answers: Queries made of other queries match the reference")]
    [MemberData(nameof(Layouts))]
    public void CompoundQueries_MatchTheReference(int segments, Model model)
    {
        using var index = new ReferenceIndex(_fixture, segments, model);
        foreach (float boost in new[] { 1f, 0.25f, 3f })
        {
            foreach (string[] words in new string[][] { ["gable"], ["gable", "market"], ["stone", "zebra", "absent"], ["absent"] })
            {
                index.Check(new SynonymQuery("body", words) { Boost = boost }, doc => index.SynonymScore(doc, "body", words, boost));
                if (model == Model.WordFrequency)
                {
                    foreach (int minimum in new[] { 0, 1, 2 })
                    {
                        index.Check(new CombinedFieldsQuery(["title", "body"], words, minimum) { Boost = boost }, doc => index.CombinedScore(doc, words, 1, 1, minimum, boost));
                        index.Check(new CombinedFieldsQuery(["title", "body"], words, minimum, new Dictionary<string, float> { ["title"] = 4, ["body"] = 0.5f }) { Boost = boost }, doc => index.CombinedScore(doc, words, 4, 0.5f, minimum, boost));
                    }
                }

                foreach (float tie in new[] { 0f, 0.3f })
                {
                    var terms = new DisjunctionMaxQuery(tie) { Boost = boost };
                    var mixed = new DisjunctionMaxQuery(tie) { Boost = boost };
                    foreach (string word in words)
                    {
                        terms.Add(new TermQuery("title", word) { Boost = 2 }).Add(new TermQuery("body", word));
                        mixed.Add(new PrefixQuery("title", word[..3])).Add(new TermQuery("body", word));
                    }
                    index.Check(terms, doc => Best(words.SelectMany(word => new[] { index.Score(doc, "title", term => term == word, 2), index.Score(doc, "body", term => term == word, 1) }), tie, boost));
                    index.Check(mixed, doc => Best(words.SelectMany(word => new[] { index.Score(doc, "title", term => term.StartsWith(word[..3], StringComparison.Ordinal), 1), index.Score(doc, "body", term => term == word, 1) }), tie, boost));
                }

                index.Check(new TermInSetQuery("body", words) { Boost = boost }, doc => doc.Words("body").Intersect(words).Any() ? boost * doc.FieldBoost : null);
                index.Check(new TermsQuery("body", words.Select(static word => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(word))) { Boost = boost }, doc => doc.Words("body").Intersect(words).Any() ? boost * doc.FieldBoost : null);
            }

            index.Check(new DisjunctionMaxQuery(0.5f) { Boost = boost }, static _ => null);
            foreach (Query inner in new Query[] { new TermQuery("body", "gable") { Boost = 2 }, new PrefixQuery("body", "gable") { Boost = 2 } })
            {
                Func<string, bool> matches = inner is TermQuery ? static term => term == "gable" : static term => term.StartsWith("gable", StringComparison.Ordinal);
                index.Check(new ConstantScoreQuery(inner, 7) { Boost = boost }, doc => index.Score(doc, "body", matches, 2) is null ? null : 7 * boost * doc.FieldBoost);
                foreach (ScoreMode mode in Enum.GetValues<ScoreMode>())
                {
                    index.Check(new FunctionScoreQuery(inner, "rank", mode) { Boost = boost }, doc => index.Score(doc, "body", matches, 2) is not { } score ? null : boost * (doc.Rank is not { } rank ? score : mode switch
                    {
                        ScoreMode.Multiply => score * rank,
                        ScoreMode.Replace => rank,
                        ScoreMode.Sum => score + rank,
                        ScoreMode.Max => Math.Max(score, rank),
                        _ => score
                    }));
                }
            }
        }
    }

    [Theory(DisplayName = "Search answers: Queries for values match the reference")]
    [InlineData(1)]
    [InlineData(5)]
    public void ValueQueries_MatchTheReference(int segments)
    {
        using var index = new ReferenceIndex(_fixture, segments, Model.WordFrequency);
        foreach (float boost in new[] { 1f, 0.25f, 3f })
        {
            foreach (string field in new[] { "title", "body", "number", "whole", "bytes", "rank", "absent" })
                index.Check(new FieldExistsQuery(field) { Boost = boost }, doc => doc.Has(field) ? boost * (field is "rank" or "bytes" ? 1 : doc.FieldBoost) : null);

            foreach (var (minimum, maximum) in new[] { (-2, 3), (0, 0), (-10, 10), (4, 2), (3, 10) })
            {
                foreach (var (includeMinimum, includeMaximum) in new[] { (true, true), (true, false), (false, true), (false, false) })
                {
                    bool Within(double value) => (includeMinimum ? value >= minimum : value > minimum) && (includeMaximum ? value <= maximum : value < maximum);
                    bool WithinBytes(byte[] value) => Within(value[0] - 100);
                    index.Check(new RangeQuery("number", minimum, maximum, includeMinimum, includeMaximum) { Boost = boost }, doc => doc.Numbers.Any(Within) ? boost * doc.FieldBoost : null);
                    index.Check(new Int64RangeQuery("whole", minimum, maximum, includeMinimum, includeMaximum) { Boost = boost }, doc => doc.Wholes.Any(static _ => true) && doc.Wholes.Any(value => Within(value)) ? boost * doc.FieldBoost : null);
                    index.Check(new RangeQuery("storedNumber", minimum, maximum, includeMinimum, includeMaximum) { Boost = boost }, doc => doc.Rank is { } rank && Within(rank) ? boost : null);
                    index.Check(new Int64RangeQuery("storedWhole", minimum, maximum, includeMinimum, includeMaximum) { Boost = boost }, doc => Within(doc.Id % 9 - 4) ? boost : null);
                    index.Check(new BinaryRangeQuery("bytes", new[] { (byte)(100 + minimum) }, new[] { (byte)(100 + maximum) }, includeMinimum, includeMaximum) { Boost = boost }, doc => doc.Bytes.Any(WithinBytes) ? boost : null);
                }

                index.Check(new PointInSetQuery("number", minimum, maximum + 0.5) { Boost = boost }, doc => doc.Numbers.Any(value => value.CompareTo(minimum) == 0 || value.CompareTo(maximum + 0.5) == 0) ? boost * doc.FieldBoost : null);
                index.Check(new Int64PointInSetQuery("whole", minimum, maximum) { Boost = boost }, doc => doc.Wholes.Any(value => value == minimum || value == maximum) ? boost * doc.FieldBoost : null);
                index.Check(new BinaryPointInSetQuery("bytes", [(byte)(100 + minimum)], [(byte)(100 + maximum)]) { Boost = boost }, doc => doc.Bytes.Any(value => value[0] == (byte)(100 + minimum) || value[0] == (byte)(100 + maximum)) ? boost : null);
            }

            index.Check(new BinaryRangeQuery("bytes", null, new byte[] { 100 }) { Boost = boost }, doc => doc.Bytes.Any(static value => value[0] <= 100) ? boost : null);
            index.Check(new BinaryRangeQuery("bytes", new byte[] { 100 }, null) { Boost = boost }, doc => doc.Bytes.Any(static value => value[0] >= 100) ? boost : null);
        }
    }

    [Fact(DisplayName = "Search answers: Stored numbers are read the same way in every language")]
    public void StoredNumbers_DoNotDependOnTheLanguage()
    {
        using var index = new ReferenceIndex(_fixture, 2, Model.WordFrequency);
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            index.Check(new RangeQuery("storedNumber", 0, 3), static doc => doc.Rank is >= 0 and <= 3 ? 1 : null);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    #region Reference

    private static Func<string, bool> Whole(string pattern)
    {
        var regex = new Regex($"^(?:{pattern})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        return term => regex.IsMatch(term);
    }

    private static bool Between(string term, string? lower, string? upper, bool includeLower, bool includeUpper)
    {
        int low = lower is null ? 1 : string.CompareOrdinal(term, lower), high = upper is null ? -1 : string.CompareOrdinal(term, upper);
        return (low > 0 || (includeLower && low == 0)) && (high < 0 || (includeUpper && high == 0));
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
                (diagonal, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }

        return row[^1];
    }

    private static double? Best(IEnumerable<double?> scores, double tie, double boost)
    {
        double[] matched = [.. scores.OfType<double>()];
        return matched.Length == 0 ? null : boost * (matched.Max() + tie * (matched.Sum() - matched.Max()));
    }

    private sealed record ReferenceDocument(int Id, Dictionary<string, string[]> Text, float FieldBoost, double[] Numbers, long[] Wholes, byte[][] Bytes, double? Rank)
    {
        public bool Deleted => Id % 7 == 3;
        public string[] Words(string field) => Text.GetValueOrDefault(field, []);
        public bool Has(string field) => field switch
        {
            "number" => Numbers.Length > 0,
            "whole" => Wholes.Length > 0,
            "bytes" => Bytes.Length > 0,
            "rank" => Rank is not null,
            _ => Words(field).Length > 0
        };
    }

    private sealed class ReferenceIndex : IDisposable
    {
        private readonly List<ReferenceDocument> _documents = [];
        private readonly Dictionary<(string Kind, string Field, string Word), double> _remembered = [];
        private readonly DirichletSimilarity _languageModel = new();
        private readonly Model _model;
        private readonly MMapDirectory _directory;
        private readonly IndexSearcher _searcher;

        public ReferenceIndex(TestDirectoryFixture fixture, int segments, Model model)
        {
            var random = new Random(20 + segments); // NOSONAR: S2245, repeatable test documents.
            string path = Path.Combine(fixture.Path, $"answers_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            _directory = new MMapDirectory(path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
            {
                for (int id = 0; id < DocumentCount; id++)
                {
                    var document = new ReferenceDocument(id, [], new[] { 1f, 1f, 0.5f, 4f }[random.Next(4)],
                        Values(random, static r => r.Next(-6, 7) + r.Next(2) / 2d), Values(random, static r => (long)r.Next(-6, 7)),
                        Values(random, static r => new[] { (byte)r.Next(94, 107) }), random.Next(3) == 0 ? null : random.Next(-8, 9) / 4d);
                    if (random.Next(3) != 0)
                        document.Text["title"] = Text(random, random.Next(1, 4));
                    if (random.Next(8) != 0)
                        document.Text["body"] = Text(random, random.Next(1, 30));
                    _documents.Add(document);
                    writer.AddDocument(Create(document));
                    if ((id + 1) % (DocumentCount / segments) == 0)
                        writer.Commit();
                }

                foreach (var document in _documents.Where(static document => document.Deleted))
                    writer.DeleteDocuments(new TermQuery("id", document.Id.ToString(CultureInfo.InvariantCulture)));
                writer.Commit();
            }

            _model = model;
            var config = new IndexSearcherConfig();
            if (model != Model.WordFrequency)
                config.Similarity = _languageModel;
            if (model == Model.OnePerField)
                config.PerFieldSimilarities = new Dictionary<string, ISimilarity> { ["title"] = Bm25Similarity.Instance };
            _searcher = new IndexSearcher(_directory, config);
            Assert.Equal(segments, _searcher.GetSegmentReaders().Count);
        }

        public void Dispose()
        {
            _searcher.Dispose();
            _directory.Dispose();
        }

        /// <summary>Requires the matches, their number, their scores and their order to be those of <paramref name="score"/>.</summary>
        public void Check(Query query, Func<ReferenceDocument, double?> score)
        {
            var expected = _documents.Where(static document => !document.Deleted).Select(document => (document.Id, Score: score(document)))
                .Where(static pair => pair.Score is not null).ToDictionary(static pair => pair.Id, static pair => pair.Score!.Value);
            string text = $"{query.GetType().Name} on {query.Field} boost {query.Boost}";
            var results = _searcher.Search(query, DocumentCount, TestContext.Current.CancellationToken);
            Assert.True(expected.Keys.Order().SequenceEqual(results.ScoreDocs.Select(static hit => hit.DocId).Order()),
                $"{text} found [{string.Join(' ', results.ScoreDocs.Select(static hit => hit.DocId).Order())}] instead of [{string.Join(' ', expected.Keys.Order())}]");
            Assert.True(results.TotalHits == expected.Count, $"{text} counted {results.TotalHits} instead of {expected.Count}");
            foreach (var hit in results.ScoreDocs)
                Assert.True(Math.Abs(hit.Score - expected[hit.DocId]) <= 2e-5 * Math.Max(1, Math.Abs(expected[hit.DocId])), $"{text} scored document {hit.DocId} {hit.Score} instead of {expected[hit.DocId]}");
            for (int i = 1; i < results.ScoreDocs.Length; i++)
                Assert.True(results.ScoreDocs[i - 1].Score >= results.ScoreDocs[i].Score, $"{text} is out of order at {i}");

            // The same query as a required clause finds the same.
            var clause = _searcher.Search(new BooleanQuery.Builder().Add(query, Occur.Must).Build(), DocumentCount, TestContext.Current.CancellationToken);
            Assert.True(clause.TotalHits == results.TotalHits && clause.ScoreDocs.OrderBy(static hit => hit.DocId).Zip(results.ScoreDocs.OrderBy(static hit => hit.DocId))
                .All(static pair => pair.First.DocId == pair.Second.DocId && Math.Abs(pair.First.Score - pair.Second.Score) <= 1e-5 * Math.Max(1, Math.Abs(pair.Second.Score))), $"{text} differs inside a Boolean query");

            // A short result has to be the start of the long one.
            var few = _searcher.Search(query, 5, TestContext.Current.CancellationToken);
            Assert.True(results.ScoreDocs.Take(5).Select(static hit => hit.Score).SequenceEqual(few.ScoreDocs.Select(static hit => hit.Score)), $"{text} has another best five");
        }

        public double? Score(ReferenceDocument document, string field, Func<string, bool> matches, float boost)
            => Score(document, field, matches, _ => boost);

        public double? Score(ReferenceDocument document, string field, Func<string, bool> matches, Func<string, double> boost)
        {
            var terms = document.Words(field).Where(matches).GroupBy(static word => word).ToArray();
            return terms.Length == 0 ? null : document.FieldBoost * terms.Sum(term =>
                boost(term.Key) * Score(field, term.Count(), document.Words(field).Length, DocumentFrequency(field, term.Key), CollectionFrequency(field, term.Key)));
        }

        /// <summary>Words with the same meaning score as one word, which is as common as the commonest of them.</summary>
        public double? SynonymScore(ReferenceDocument document, string field, string[] words, float boost)
        {
            int frequency = document.Words(field).Count(words.Contains);
            return frequency == 0 ? null : boost * document.FieldBoost * Score(field, frequency, document.Words(field).Length,
                words.Max(word => DocumentFrequency(field, word)), words.Sum(word => CollectionFrequency(field, word)));
        }

        public double? CombinedScore(ReferenceDocument document, string[] words, double titleWeight, double bodyWeight, int minimum, float boost)
        {
            double total = 0;
            int matched = 0;
            foreach (string word in words)
            {
                double frequency = Part("title", titleWeight) + Part("body", bodyWeight);
                if (frequency <= 0)
                    continue;
                matched++;
                int common = (int)Remember("either", "", word, () => _documents.Count(other => !other.Deleted && (other.Words("title").Contains(word) || other.Words("body").Contains(word))));
                total += InverseFrequency(common) * frequency * 2.2 / (frequency + 1.2);

                double Part(string field, double weight) => weight * document.FieldBoost * document.Words(field).Count(other => other == word)
                    / (0.25 + 0.75 * document.Words(field).Length / AverageLength(field));
            }

            return matched >= Math.Max(1, minimum) ? total * boost : null;
        }

        private double Score(string field, int frequency, int length, int documentFrequency, long collectionFrequency)
        {
            double average = AverageLength(field);
            if (_model == Model.WordFrequency || (_model == Model.OnePerField && field == "title"))
                return InverseFrequency(documentFrequency) * frequency * 2.2 / (frequency + 1.2 * (0.25 + 0.75 * length / average));
            long allWords = (long)Remember("words", field, "", () => _documents.Where(static document => !document.Deleted).Sum(document => document.Words(field).Length));
            var (first, second, third) = _languageModel.PrecomputeLmFactors(DocumentCount, documentFrequency, (float)average, collectionFrequency, allWords);
            return _languageModel.ScoreLmPrecomputed(first, second, third, frequency, length);
        }

        private static double InverseFrequency(int documentFrequency) => Math.Log(1 + (DocumentCount - documentFrequency + 0.5) / (documentFrequency + 0.5));

        // Deleted documents still count towards how common a word is until they are merged away.
        private int DocumentFrequency(string field, string word) => (int)Remember("documents", field, word, () => _documents.Count(document => document.Words(field).Contains(word)));

        private long CollectionFrequency(string field, string word) => (long)Remember("uses", field, word, () => _documents.Sum(document => document.Words(field).Count(other => other == word)));

        private double AverageLength(string field) => Remember("length", field, "", () => _documents.Where(document => !document.Deleted && document.Words(field).Length > 0).Average(document => document.Words(field).Length));

        private double Remember(string kind, string field, string word, Func<double> calculate)
            => _remembered.TryGetValue((kind, field, word), out double value) ? value : _remembered[(kind, field, word)] = calculate();

        private static T[] Values<T>(Random random, Func<Random, T> next)
            => [.. Enumerable.Range(0, new[] { 0, 1, 1, 1, 3 }[random.Next(5)]).Select(_ => next(random))];

        private static string[] Text(Random random, int length) => [.. Enumerable.Range(0, length).Select(_ => Words[random.Next(Words.Length)])];

        private static LeanDocument Create(ReferenceDocument reference)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", reference.Id.ToString(CultureInfo.InvariantCulture)));
            foreach (var (field, words) in reference.Text)
                document.Add(new TextField(field, string.Join(' ', words), stored: false, reference.FieldBoost));
            foreach (double number in reference.Numbers)
                document.Add(new NumericField("number", number, stored: false, reference.FieldBoost));
            foreach (long whole in reference.Wholes)
                document.Add(new Int64Field("whole", whole, stored: false, reference.FieldBoost));
            foreach (byte[] bytes in reference.Bytes)
                document.Add(new BinaryField("bytes", bytes));
            if (reference.Rank is { } rank)
            {
                document.Add(new NumericField("rank", rank));
                document.Add(new StoredField("storedNumber", rank));
            }

            document.Add(new StoredField("storedWhole", (long)(reference.Id % 9 - 4)));
            return document;
        }
    }

    #endregion
}

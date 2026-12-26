using System.Collections.Concurrent;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Searches change their way of working at fixed sizes, such as the number of clauses or the length of a word. The
/// answers must be the same on either side, so these tests compare them with a plain description of each search.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class RouteLimitReferenceTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "routes-");
    public RouteLimitReferenceTests() => Directory.CreateDirectory(_path);
    public void Dispose() => Directory.Delete(_path, true);

    [Fact(DisplayName = "Route limits: Any number of optional words finds and scores the same documents")]
    public void OptionalClauses_AgreeAcrossTheLimit()
    {
        const int documents = 400;
        const int vocabulary = 140;
        var random = new Random(41); // NOSONAR: S2245, repeatable test data.
        var words = new HashSet<int>[documents];
        using var directory = new MMapDirectory(_path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 150, DurableCommits = false }))
        {
            for (int id = 0; id < documents; id++)
            {
                words[id] = [.. Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.Next(vocabulary))];
                var document = new LeanDocument();
                document.Add(new TextField("body", string.Join(' ', words[id].Select(static word => $"w{word}"))));
                document.Add(new NumericField("number", id));
                document.Add(new StringField("kind", id % 3 == 0 ? "third" : "other"));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        using var searcher = new IndexSearcher(directory);
        var alone = Enumerable.Range(0, vocabulary)
            .Select(word => searcher.Search(new TermQuery("body", $"w{word}"), documents).ScoreDocs.ToDictionary(static hit => hit.DocId, static hit => hit.Score))
            .ToArray();
        var third = searcher.Search(new TermQuery("kind", "third"), documents).ScoreDocs.ToDictionary(static hit => hit.DocId, static hit => hit.Score);
        Assert.Equal((documents + 2) / 3, third.Count);

        foreach (int clauses in (int[])[63, 64, 65, vocabulary])
        foreach (int atLeast in (int[])[0, 1, 2, 4])
        foreach (bool withoutRange in (bool[])[false, true])
        foreach (bool required in (bool[])[false, true])
        {
            var builder = new BooleanQuery.Builder();
            for (int word = 0; word < clauses; word++)
                builder.Add(new TermQuery("body", $"w{word}"), Occur.Should);
            if (withoutRange) builder.Add(new RangeQuery("number", 100, 220), Occur.MustNot);
            if (required) builder.Add(new TermQuery("kind", "third"), Occur.Must);
            builder.SetMinimumNumberShouldMatch(atLeast);

            var expected = new SortedDictionary<int, float>();
            for (int id = 0; id < documents; id++)
            {
                int[] matching = [.. words[id].Where(word => word < clauses)];
                if (matching.Length < (required ? atLeast : Math.Max(1, atLeast))) continue;
                if (withoutRange && id is >= 100 and <= 220) continue;
                if (required && id % 3 != 0) continue;
                expected[id] = matching.Sum(word => alone[word][id]) + (required ? third[id] : 0);
            }

            string name = $"{clauses} clauses, at least {atLeast}, without the range {withoutRange}, required word {required}";
            var all = searcher.Search(builder.Build(), documents);
            Assert.True(expected.Keys.SequenceEqual(all.ScoreDocs.Select(static hit => hit.DocId).Order()), name);
            Assert.Equal(expected.Count, all.TotalHits);
            foreach (var hit in all.ScoreDocs)
                Assert.True(Math.Abs(expected[hit.DocId] - hit.Score) < 0.001, $"{name}: document {hit.DocId} scored {hit.Score}, not {expected[hit.DocId]}");
            Assert.Equal(all.ScoreDocs.Take(7).Select(static hit => hit.DocId), searcher.Search(builder.Build(), 7).ScoreDocs.Select(static hit => hit.DocId));
        }
    }

    [Fact(DisplayName = "Route limits: More patterns than a reader remembers still find the right words")]
    public void RememberedPatterns_AreDroppedSafely()
    {
        const int documents = 500;
        var random = new Random(43); // NOSONAR: S2245, repeatable test data.
        string[] words = [.. Enumerable.Range(0, documents).Select(_ => string.Concat(Enumerable.Range(0, random.Next(3, 7)).Select(_ => "aeirst"[random.Next(6)])))];
        using var directory = new MMapDirectory(_path);
        WriteWords(directory, words);
        using var searcher = new IndexSearcher(directory);
        var searches = new List<(string Name, Query Query, int[] Expected)>();
        foreach (string word in words.Distinct().Take(200))
        {
            string pattern = $"{word[0]}*{word[^1]}?";
            searches.Add((pattern, new WildcardQuery("word", pattern, 10_000), Matching(other => other.Length >= 3 && other[0] == word[0] && other[^2] == word[^1])));
            searches.Add(($"{word}~1", new FuzzyQuery("word", word, 1, 10_000), Matching(other => Distance(word, other) <= 1)));
        }
        Assert.True(searches.Select(static search => search.Name).Distinct().Count() > 192);

        var wrong = new ConcurrentQueue<string>();
        Parallel.For(0, searches.Count * 3, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var (name, query, expected) = searches[i % searches.Count];
            if (!expected.SequenceEqual(searcher.Search(query, documents).ScoreDocs.Select(static hit => hit.DocId).Order()))
                wrong.Enqueue(name);
        });
        Assert.Empty(wrong);

        int[] Matching(Func<string, bool> matches) => [.. Enumerable.Range(0, documents).Where(id => matches(words[id]))];
    }

    [Theory(DisplayName = "Route limits: Words of any length can be found")]
    [InlineData("a")]
    [InlineData("é")]
    [InlineData("語")]
    public void LongWords_AreFound(string letter)
    {
        int[] lengths = [.. Enumerable.Range(76, 14), .. Enumerable.Range(120, 14), .. Enumerable.Range(248, 14), .. Enumerable.Range(1_018, 12), .. Enumerable.Range(4_090, 12)];
        string[] words = [.. lengths.SelectMany(length => new[] { string.Concat(Enumerable.Repeat(letter, length - 1)) + "x", string.Concat(Enumerable.Repeat(letter, length - 1)) + "y" })];
        using var directory = new MMapDirectory(_path);
        WriteWords(directory, words);
        using var searcher = new IndexSearcher(directory);

        for (int id = 0; id < words.Length; id++)
        {
            string word = words[id];
            Assert.Equal([id], Find(new TermQuery("word", word)));
            Assert.Equal([id], Find(new PrefixQuery("word", word)));
            Assert.Equal([id], Find(new WildcardQuery("word", $"{word[..^2]}?{word[^1]}")));
            Assert.Equal(
                Enumerable.Range(0, words.Length).Where(other => words[other].Length >= word.Length && words[other][^1] == word[^1]),
                Find(new WildcardQuery("word", $"{word[..^1]}*{word[^1]}")));
        }
        Assert.Empty(Find(new TermQuery("word", words[^1] + "z")));

        IEnumerable<int> Find(Query query) => searcher.Search(query, words.Length).ScoreDocs.Select(static hit => hit.DocId).Order();
    }

    private static void WriteWords(MMapDirectory directory, string[] words)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DurableCommits = false });
        foreach (string word in words)
        {
            var document = new LeanDocument();
            document.Add(new StringField("word", word));
            writer.AddDocument(document);
        }
        writer.Commit();
    }

    private static int Distance(string left, string right)
    {
        var row = Enumerable.Range(0, right.Length + 1).ToArray();
        for (int i = 1; i <= left.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= right.Length; j++)
            {
                int above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (left[i - 1] == right[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[^1];
    }
}

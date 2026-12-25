using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Compares the vector graph with a plain reference version: every link after building, and every result, visit and
/// fallback when searching. The vectors are random, so no two distances are equal.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class HnswReferenceTests
{
    [Theory(DisplayName = "HNSW: A built graph has exactly the links it should")]
    [InlineData(2, 0, 1, 60)]
    [InlineData(2, 3, 8, 150)]
    [InlineData(4, 0, 20, 200)]
    [InlineData(4, 4, 200, 150)]
    [InlineData(16, 0, 40, 200)]
    public void Build_MatchesReference(int m, int m0, int efConstruction, int count)
    {
        var config = new HnswBuildConfig { M = m, M0 = m0, EfConstruction = efConstruction };
        var vectors = CreateVectors(count);
        var source = new InMemoryVectorSource(vectors, Dimension);
        using var graph = new HnswGraph(source, config, seed: 11);
        var expected = new Reference(vectors, config, seed: 11);
        int inserted = 0;
        foreach (int id in vectors.Keys)
        {
            // Closing a graph and opening it again part of the way must change nothing.
            if (++inserted % 50 == 0)
            {
                graph.Freeze();
                RequireSame(expected, graph);
                graph.Thaw();
                Assert.False(graph.IsReadOnly);
            }

            Assert.False(graph.ContainsNode(id));
            graph.Insert(id);
            expected.Insert(id);
            Assert.True(graph.ContainsNode(id));
            RequireSame(expected, graph);
        }

        graph.Freeze();
        graph.Freeze();
        RequireSame(expected, graph);
        Assert.All(vectors.Keys, id => Assert.True(graph.ContainsNode(id)));
        Assert.False(graph.ContainsNode(1));
        Assert.True(graph.GetNeighbours(1, 0).IsEmpty);
        Assert.True(graph.MaxLevel > 0, "The graph has only one level.");
    }

    [Theory(DisplayName = "HNSW: A search returns and reports exactly what it should")]
    [InlineData(2, 2)]
    [InlineData(4, 30)]
    public void Search_MatchesReference(int m, int efConstruction)
    {
        const int count = 200;
        var config = new HnswBuildConfig { M = m, EfConstruction = efConstruction };
        var vectors = CreateVectors(count);
        using var graph = new HnswGraph(new InMemoryVectorSource(vectors, Dimension), config, seed: 5);
        var expected = new Reference(vectors, config, seed: 5);
        foreach (int id in vectors.Keys)
        {
            graph.Insert(id);
            expected.Insert(id);
        }

        graph.Freeze();
        int fallbacks = 0, retries = 0;
        var filters = new Func<int, bool>?[] { null, static id => id % 2 == 0, static id => id % 60 == 0, static _ => false };
        for (int query = 0; query < 12; query++)
        {
            float[] vector = Vector(10_000 + query);
            foreach (int ef in new[] { 1, 3, 10, 60, count, int.MaxValue })
            foreach (int topK in new[] { 0, 1, 5, 40 })
            foreach (var allowed in filters)
            foreach (var kept in filters)
            {
                var options = new HnswTraversalOptions { Ef = ef, TopK = topK, AllowList = Bits(allowed), PostFilterMask = Bits(kept), MaxPostFilterRetries = query % 4 };
                var results = graph.Search(vector, options, out var stats);
                var (ids, visited, scanned, retried) = expected.Search(vector, ef, topK, allowed, kept, query % 4);
                Assert.Equal(ids, results.Select(static result => result.DocId));
                Assert.All(results, result => Assert.Equal(VectorMath.DotProduct(vector, vectors[result.DocId].Span), result.Score));
                Assert.Equal((visited, graph.MaxLevel, scanned, scanned > 0), (stats.NodesVisited, stats.LayersDescended, stats.ScannedVectors, stats.UsedExhaustiveFallback));

                // Whatever the settings, a search for a number of results finds that many if they exist.
                int eligible = vectors.Keys.Count(id => (allowed is null || allowed(id)) && (kept is null || kept(id)));
                if (topK > 0)
                    Assert.Equal(Math.Min(topK, eligible), results.Count);
                fallbacks += scanned > 0 ? 1 : 0;
                retries += retried;
            }
        }

        Assert.True(fallbacks > 0 && retries > 0, $"{fallbacks} fallbacks and {retries} retries.");

        IBitSet? Bits(Func<int, bool>? filter)
        {
            if (filter is null)
                return null;
            var bitmap = new RoaringBitmap();
            foreach (int id in vectors.Keys.Where(filter))
                bitmap.Add(id);
            return new RoaringBitmapBitSet(bitmap);
        }
    }

    [Theory(DisplayName = "HNSW: A search of a whole compressed graph returns the best scores of all")]
    [InlineData(false)]
    [InlineData(true)]
    public void CompressedGraph_FullSearchIsExact(bool binary)
    {
        var vectors = CreateVectors(150);
        float[] centroid = new float[Dimension];
        const float low = -1f, step = 2f / 255f;
        IVectorSource source = binary ? new BBQMemoryVectorSource(vectors, Dimension, centroid) : new Int8QuantisedMemoryVectorSource(vectors, Dimension, low, step);
        using var graph = new HnswGraph(source, new HnswBuildConfig { M = 4, EfConstruction = 30 }, seed: 5);
        foreach (int id in vectors.Keys)
            graph.Insert(id);
        for (int level = 0; level <= graph.MaxLevel; level++)
        {
            foreach (int id in graph.GetNodesAtLevel(level))
            {
                int[] links = graph.GetNeighbours(id, level).ToArray();
                Assert.True(links.Length <= (level == 0 ? 8 : 4) && links.Distinct().Count() == links.Length && !links.Contains(id));
                Assert.All(links, link => Assert.Contains(link, graph.GetNodesAtLevel(level)));
            }
        }

        graph.Freeze();
        for (int query = 0; query < 10; query++)
        {
            float[] vector = Vector(10_000 + query);
            double[] best = [.. vectors.Keys.Select(Score).OrderDescending().Take(20)];
            var results = graph.Search(vector, new HnswTraversalOptions { Ef = 150, TopK = 20 });
            Assert.Equal(20, results.Select(static result => result.DocId).Distinct().Count());
            for (int i = 0; i < best.Length; i++)
            {
                Assert.Equal(best[i], results[i].Score, 1e-3);
                Assert.Equal(Score(results[i].DocId), results[i].Score, 1e-3);
            }

            double Score(int id)
            {
                var stored = vectors[id].Span;
                double score = 0;
                for (int i = 0; i < Dimension; i++)
                {
                    // One bit for each dimension that agrees in sign, or a byte for each value.
                    score += binary
                        ? vector[i] > 0 == stored[i] > 0 ? 1 : -1
                        : vector[i] * (low + step * Math.Floor((stored[i] - low) / step + 0.5));
                }

                return score;
            }
        }
    }

    #region Helpers

    private const int Dimension = 12;

    private static Dictionary<int, ReadOnlyMemory<float>> CreateVectors(int count)
        // Documents without vectors lie between those with them, and they are not inserted in order.
        => Enumerable.Range(0, count).Select(i => i * 7 % count * 3).ToDictionary(static id => id, static id => (ReadOnlyMemory<float>)Vector(id));

    private static float[] Vector(int seed)
        => VectorGraphTestData.Normalise(VectorGraphTestData.Gaussian(new Random(seed), Dimension, 1f)); // NOSONAR: S2245, a seeded generator makes a failure repeatable; nothing here is security-sensitive.

    private static void RequireSame(Reference expected, HnswGraph graph)
    {
        Assert.Equal((expected.Entry, expected.Levels.Count - 1, expected.Levels[0].Count), (graph.EntryPoint, graph.MaxLevel, graph.NodeCount));
        Assert.Equal(expected.Levels.Count, graph.LevelCount);
        for (int level = 0; level < expected.Levels.Count; level++)
        {
            Assert.Equal(expected.Levels[level].Keys.Order(), graph.GetNodesAtLevel(level).Order());
            foreach (var (id, links) in expected.Levels[level])
                Assert.True(links.SequenceEqual(graph.GetNeighbours(id, level).ToArray()), $"Document {id} has different links on level {level}.");
        }
    }

    /// <summary>The published method, with plain lists that are sorted whenever an order is needed.</summary>
    private sealed class Reference(Dictionary<int, ReadOnlyMemory<float>> vectors, HnswBuildConfig config, int seed)
    {
        private readonly Random _random = new(seed); // NOSONAR: S2245, this must follow the graph's own generator.

        internal List<Dictionary<int, List<int>>> Levels { get; } = [];
        internal int Entry { get; private set; } = -1;

        internal void Insert(int id)
        {
            int top = (int)Math.Floor(-Math.Log(_random.NextDouble()) / Math.Log(config.M));
            float[] vector = vectors[id].ToArray();
            int highest = Levels.Count - 1;
            List<int> entries = [Entry];
            for (int level = highest; level > top; level--)
                entries = [Descend(vector, entries[0], level)];
            for (int level = Math.Min(highest, top); level >= 0; level--)
            {
                int most = level == 0 ? config.EffectiveM0 : config.M;
                entries = SearchLayer(vector, entries, config.EfConstruction, level, null).Found;
                var links = Choose(id, entries, most);
                Levels[level][id] = links;
                foreach (int link in links)
                {
                    var back = Levels[level][link];
                    back.Add(id);
                    if (back.Count > most)
                        Levels[level][link] = Choose(link, [.. back.OrderBy(other => Distance(vectors[link].Span, other))], most);
                }
            }

            if (top <= highest)
                return;
            while (Levels.Count <= top)
                Levels.Add(new Dictionary<int, List<int>> { [id] = [] });
            Entry = id;
        }

        internal (List<int> Found, int Visited, int Scanned, int Retried) Search(
            float[] query, int ef, int topK, Func<int, bool>? allowed, Func<int, bool>? kept, int retries)
        {
            int count = Levels[0].Count, start = Entry, visited = 0, retried = 0;
            for (int level = Levels.Count - 1; level > 0; level--)
                start = Descend(query, start, level);
            ef = Math.Min(ef, count);
            while (true)
            {
                var (found, reached) = SearchLayer(query, [start], ef, 0, allowed);
                visited += reached;
                bool everything = reached == count;
                var results = found.Where(Keeps).ToList();
                int target = topK > 0 ? topK : results.Count;
                if (results.Count < target && retried < retries && kept is not null && ef < count)
                {
                    ef = Math.Min(ef * 2, count);
                    retried++;
                    continue;
                }

                if (results.Count < target && ef >= target && start != Entry)
                {
                    var (more, reachedFromEntry) = SearchLayer(query, [Entry], ef, 0, allowed);
                    visited += reachedFromEntry;
                    everything |= reachedFromEntry == count;
                    results = [.. found.Union(more).OrderBy(id => Distance(query, id)).Take(ef).Where(Keeps)];
                }

                // Looking at every vector again is pointless when the search saw them all and had room for each.
                int scanned = 0;
                if (results.Count < target && !(everything && (ef == count || kept is null && ef >= target)))
                {
                    results = [.. Levels[0].Keys.Where(id => (allowed is null || allowed(id)) && Keeps(id)).OrderBy(id => Distance(query, id))];
                    scanned = count;
                }

                return ([.. results.Take(target)], visited, scanned, retried);
            }

            bool Keeps(int id) => kept is null || kept(id);
        }

        private float Distance(ReadOnlySpan<float> query, int id) => -VectorMath.DotProduct(query, vectors[id].Span);

        private int Descend(float[] query, int current, int level)
        {
            while (true)
            {
                int best = Levels[level][current].Append(current).MinBy(id => Distance(query, id));
                if (best == current)
                    return current;
                current = best;
            }
        }

        private (List<int> Found, int Visited) SearchLayer(float[] query, List<int> entries, int ef, int level, Func<int, bool>? allowed)
        {
            var visited = new HashSet<int>(entries);
            var waiting = new List<int>(entries);
            var found = Nearest(entries.Where(IsAllowed));
            while (waiting.Count > 0)
            {
                int current = waiting.MinBy(id => Distance(query, id));
                waiting.Remove(current);
                if (found.Count == ef && Distance(query, current) > Distance(query, found[^1]))
                    break;
                foreach (int next in Levels[level][current].Where(visited.Add))
                {
                    if (found.Count == ef && Distance(query, next) >= Distance(query, found[^1]))
                        continue;
                    waiting.Add(next);
                    if (IsAllowed(next))
                        found = Nearest(found.Append(next));
                }
            }

            return (found, visited.Count);

            bool IsAllowed(int id) => allowed is null || allowed(id);
            List<int> Nearest(IEnumerable<int> ids) => [.. ids.OrderBy(id => Distance(query, id)).Take(ef)];
        }

        /// <summary>Takes the nearest first, leaving out any that is nearer to one already taken.</summary>
        private List<int> Choose(int id, List<int> nearestFirst, int most)
        {
            var chosen = new List<int>();
            foreach (int candidate in nearestFirst)
            {
                float distance = Distance(vectors[id].Span, candidate);
                if (chosen.Count < most && chosen.TrueForAll(other => Distance(vectors[candidate].Span, other) >= distance))
                    chosen.Add(candidate);
            }

            return chosen;
        }
    }

    #endregion
}

using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Codecs.Vectors;
namespace Rowles.LeanCorpus.Codecs.Hnsw;

internal sealed partial class HnswGraph
{
    /// <summary>
    /// Searches the graph for the closest documents to a query vector.
    /// Safe for concurrent callers once <see cref="Freeze"/> has been called.
    /// </summary>
    public IReadOnlyList<HnswSearchResult> Search(ReadOnlySpan<float> query, HnswTraversalOptions options)
        => SearchCore(query, options, out _);

    /// <summary>
    /// Searches the graph and returns per-call statistics for diagnostics and metrics.
    /// </summary>
    internal IReadOnlyList<HnswSearchResult> Search(
        ReadOnlySpan<float> query,
        HnswTraversalOptions options,
        out HnswSearchStats stats)
        => SearchCore(query, options, out stats);

    private IReadOnlyList<HnswSearchResult> SearchCore(
        ReadOnlySpan<float> query,
        HnswTraversalOptions options,
        out HnswSearchStats stats)
    {
        ArgumentNullException.ThrowIfNull(options);
        stats = default;
        if (NodeCount == 0 || EntryPoint == NoEntryPoint || !_vectors.HasVector(EntryPoint))
            return Array.Empty<HnswSearchResult>();

        PreparedBbqQuery? preparedQuery = _bbqOsqSource?.PrepareBbqQuery(query);

        int currentEntry = EntryPoint;
        int layersDescended = 0;
        for (int l = MaxLevel; l > 0; l--)
        {
            currentEntry = GreedyDescent(query, preparedQuery, currentEntry, l);
            layersDescended++;
        }

        int ef = Math.Clamp(options.Ef, 1, NodeCount);
        int retriesLeft = options.MaxPostFilterRetries;
        IReadOnlyList<HnswSearchResult> results;
        int totalVisited = 0;
        int scannedVectors = 0;
        bool usedExhaustiveFallback = false;
        HnswExhaustiveFallbackReason fallbackReason = HnswExhaustiveFallbackReason.None;

        while (true)
        {
            var raw = SearchLayer(query, preparedQuery, [currentEntry], ef, level: 0, options.AllowList, out int visitedThisIteration);
            totalVisited += visitedThisIteration;
            bool graphFullyVisited = visitedThisIteration >= NodeCount;
            var ranked = SortAscByDistance(raw);
            var filtered = options.PostFilterMask is null
                ? ranked
                : ranked.Where(r => options.PostFilterMask.Contains(r.DocId)).ToList();

            int target = options.TopK > 0 ? options.TopK : filtered.Count;
            if (filtered.Count >= target || retriesLeft <= 0 || options.PostFilterMask is null || ef >= NodeCount)
            {
                if (filtered.Count < target && ef >= target && currentEntry != EntryPoint)
                {
                    // Greedy descent can land in a directed region that cannot reach enough
                    // nodes to fill the requested shortlist. Retry from the persisted entry
                    // point before returning an underfilled result set.
                    var entryPointResults = SearchLayer(
                        query, preparedQuery, [EntryPoint], ef, level: 0, options.AllowList, out int entryPointVisited);
                    totalVisited += entryPointVisited;
                    graphFullyVisited |= entryPointVisited >= NodeCount;
                    ranked = MergeCandidates(ranked, SortAscByDistance(entryPointResults), ef);
                    filtered = options.PostFilterMask is null
                        ? ranked
                        : ranked.Where(r => options.PostFilterMask.Contains(r.DocId)).ToList();
                }

                bool exhaustiveCandidatesAlreadyAvailable = graphFullyVisited
                    && (ef >= NodeCount || options.PostFilterMask is null && ef >= target);
                if (filtered.Count < target && !exhaustiveCandidatesAlreadyAvailable)
                {
                    // Directed HNSW reachability can leave fewer candidates than TopK even
                    // after the entry-point retry. Complete only this underfilled query with
                    // an exact scan using the graph's active metric.
                    filtered = ScanMetricTopK(
                        query,
                        preparedQuery,
                        target,
                        options.AllowList,
                        options.PostFilterMask,
                        out scannedVectors);
                    usedExhaustiveFallback = true;
                    fallbackReason = HnswExhaustiveFallbackReason.UnderfilledAfterTraversal;
                }

                results = filtered
                    .Take(options.TopK > 0 ? options.TopK : filtered.Count)
                    .Select(c => new HnswSearchResult(c.DocId, -c.Distance))
                    .ToArray();
                break;
            }

            ef = ef > NodeCount / 2 ? NodeCount : ef * 2;
            retriesLeft--;
        }

        stats = new HnswSearchStats(
            totalVisited,
            layersDescended,
            scannedVectors,
            usedExhaustiveFallback,
            fallbackReason);
        return results;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int GreedyDescent(
        ReadOnlySpan<float> query,
        PreparedBbqQuery? preparedQuery,
        int entry,
        int level)
    {
        int current = entry;
        float currentDist = QueryDistance(query, preparedQuery, current);
        int tieBudget = Math.Min(M, NodeCount - 1);
        if (tieBudget <= 0)
            return current;

        using var scratch = HnswSearchScratch.Borrow();
        var visited = scratch.Visited;
        var tiedCandidates = scratch.GreedyTieCandidates;
        int maximumPlateauNodes = tieBudget + 1;

        while (true)
        {
            visited.Add(current);
            tiedCandidates.Add(current);
            int best = current;
            float bestDist = currentDist;

            for (int candidateIndex = 0; candidateIndex < tiedCandidates.Count; candidateIndex++)
            {
                int plateauNode = tiedCandidates[candidateIndex];
                foreach (var neighbour in GetNeighbours(plateauNode, level))
                {
                    if (!_vectors.HasVector(neighbour)) continue;

                    float distance = QueryDistance(query, preparedQuery, neighbour);
                    if (distance < bestDist
                        || (distance == bestDist && distance < currentDist && neighbour < best)) // NOSONAR: S1244, exact ties are broken by node, which keeps the order total.
                    {
                        best = neighbour;
                        bestDist = distance;
                    }

                    if (distance == currentDist // NOSONAR: S1244, exact ties are broken by node, which keeps the order total.
                        && visited.Count < maximumPlateauNodes
                        && visited.Add(neighbour))
                    {
                        tiedCandidates.Add(neighbour);
                    }
                }

                int firstPending = candidateIndex + 1;
                if (firstPending < tiedCandidates.Count)
                    tiedCandidates.Sort(firstPending, tiedCandidates.Count - firstPending, Comparer<int>.Default);
            }

            if (!(bestDist < currentDist))
                return current;

            current = best;
            currentDist = bestDist;
            visited.Clear();
            tiedCandidates.Clear();
        }
    }

    /// <summary>
    /// Returns up to <paramref name="ef"/> candidate (docId, distance) pairs reachable
    /// from the entry points at the given layer. Order of the returned list is unspecified.
    /// </summary>
    private List<(int DocId, float Distance)> SearchLayer(
        ReadOnlySpan<float> query,
        PreparedBbqQuery? preparedQuery,
        IReadOnlyList<int> entryPoints,
        int ef,
        int level,
        IBitSet? allowList,
        out int nodesVisited)
    {
        using var scratch = HnswSearchScratch.Borrow();
        var visited = scratch.Visited;
        bool useBbqOsqTies = preparedQuery is not null;
        int boundaryTieBudget = ef;
        int boundaryTiesQueued = 0;

        foreach (var ep in entryPoints)
        {
            if (_vectors.HasVector(ep) && visited.Add(ep))
            {
                float d = QueryDistance(query, preparedQuery, ep);
                if (useBbqOsqTies)
                    scratch.BbqOsqFrontier.Enqueue(ep, (d, ep));
                else
                    scratch.Frontier.Enqueue(ep, d);
                if (allowList is null || allowList.Contains(ep))
                {
                    if (useBbqOsqTies)
                    {
                        scratch.BbqOsqResults.Enqueue(ep, (d, ep));
                        if (scratch.BbqOsqResults.Count > ef) scratch.BbqOsqResults.Dequeue();
                    }
                    else
                    {
                        scratch.Results.Enqueue(ep, d);
                        if (scratch.Results.Count > ef) scratch.Results.Dequeue();
                    }
                }
            }
        }

        while (useBbqOsqTies ? scratch.BbqOsqFrontier.Count > 0 : scratch.Frontier.Count > 0)
        {
            int current;
            float currentDist;
            if (useBbqOsqTies)
            {
                if (!scratch.BbqOsqFrontier.TryDequeue(out current, out var priority))
                    break;
                currentDist = priority.Distance;
            }
            else if (!scratch.Frontier.TryDequeue(out current, out currentDist))
            {
                break;
            }

            bool resultsFull = useBbqOsqTies
                ? scratch.BbqOsqResults.Count >= ef
                : scratch.Results.Count >= ef;
            if (resultsFull)
            {
                bool hasWorst;
                float worstInResult;
                if (useBbqOsqTies)
                {
                    hasWorst = scratch.BbqOsqResults.TryPeek(out _, out var worstPriority);
                    worstInResult = worstPriority.Distance;
                }
                else
                {
                    hasWorst = scratch.Results.TryPeek(out _, out worstInResult);
                }
                if (hasWorst && currentDist > worstInResult)
                    break;
            }

            foreach (var neighbour in GetNeighbours(current, level))
            {
                if (!_vectors.HasVector(neighbour) || !visited.Add(neighbour)) continue;

                float d = QueryDistance(query, preparedQuery, neighbour);
                resultsFull = useBbqOsqTies
                    ? scratch.BbqOsqResults.Count >= ef
                    : scratch.Results.Count >= ef;
                bool eligibleForResults = allowList is null || allowList.Contains(neighbour);
                bool strictlyInsideSearchWindow;
                bool onSearchBoundary;
                if (useBbqOsqTies)
                {
                    if (!resultsFull)
                    {
                        strictlyInsideSearchWindow = true;
                        onSearchBoundary = false;
                    }
                    else
                    {
                        bool hasCurrentWorst = scratch.BbqOsqResults.TryPeek(out int worstDocId, out var currentWorst);
                        strictlyInsideSearchWindow = hasCurrentWorst
                            && CompareCandidates(d, neighbour, currentWorst.Distance, worstDocId) < 0;
                        onSearchBoundary = hasCurrentWorst
                            && d == currentWorst.Distance && !strictlyInsideSearchWindow; // NOSONAR: S1244, an exact tie with the last kept result is what is asked.
                    }
                }
                else
                {
                    if (!resultsFull)
                    {
                        strictlyInsideSearchWindow = true;
                        onSearchBoundary = false;
                    }
                    else
                    {
                        bool hasCurrentWorst = scratch.Results.TryPeek(out _, out float currentWorst);
                        strictlyInsideSearchWindow = hasCurrentWorst && d < currentWorst;
                        onSearchBoundary = hasCurrentWorst && d == currentWorst; // NOSONAR: S1244, an exact tie with the last kept result is what is asked.
                    }
                }
                bool exploreBoundaryTie = onSearchBoundary && boundaryTiesQueued < boundaryTieBudget;

                if (strictlyInsideSearchWindow || exploreBoundaryTie)
                {
                    // Eligibility controls whether a node may be returned, not whether
                    // it can connect the entry point to better eligible neighbours.
                    if (useBbqOsqTies)
                        scratch.BbqOsqFrontier.Enqueue(neighbour, (d, neighbour));
                    else
                        scratch.Frontier.Enqueue(neighbour, d);
                    if (exploreBoundaryTie)
                        boundaryTiesQueued++;

                    // Keep the returned set to strict improvements. Boundary ties are
                    // traversal bridges only, so they cannot evict an existing result.
                    if (eligibleForResults && strictlyInsideSearchWindow)
                    {
                        if (useBbqOsqTies)
                        {
                            scratch.BbqOsqResults.Enqueue(neighbour, (d, neighbour));
                            if (scratch.BbqOsqResults.Count > ef) scratch.BbqOsqResults.Dequeue();
                        }
                        else
                        {
                            scratch.Results.Enqueue(neighbour, d);
                            if (scratch.Results.Count > ef) scratch.Results.Dequeue();
                        }
                    }
                }
            }
        }

        var output = new List<(int DocId, float Distance)>(useBbqOsqTies
            ? scratch.BbqOsqResults.Count
            : scratch.Results.Count);
        if (useBbqOsqTies)
        {
            while (scratch.BbqOsqResults.TryDequeue(out int id, out var priority))
                output.Add((id, priority.Distance));
        }
        else
        {
            while (scratch.Results.TryDequeue(out int id, out float dist))
                output.Add((id, dist));
        }
        nodesVisited = visited.Count;
        return output;
    }

    private List<(int DocId, float Distance)> SortAscByDistance(List<(int DocId, float Distance)> list)
    {
        if (_bbqOsqSource is null)
            list.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        else
            list.Sort(static (a, b) => CompareCandidates(a.Distance, a.DocId, b.Distance, b.DocId));
        return list;
    }

    private static List<(int DocId, float Distance)> MergeCandidates(
        IReadOnlyList<(int DocId, float Distance)> first,
        IReadOnlyList<(int DocId, float Distance)> second,
        int maximumCount)
    {
        int capacity = (int)Math.Min(maximumCount, (long)first.Count + second.Count);
        var bestByDocument = new Dictionary<int, float>(capacity);
        AddCandidates(first);
        AddCandidates(second);

        return bestByDocument
            .Select(static pair => (DocId: pair.Key, Distance: pair.Value))
            .OrderBy(static candidate => candidate.Distance)
            .ThenBy(static candidate => candidate.DocId)
            .Take(maximumCount)
            .ToList();

        void AddCandidates(IReadOnlyList<(int DocId, float Distance)> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (!bestByDocument.TryGetValue(candidate.DocId, out float existingDistance)
                    || candidate.Distance < existingDistance)
                {
                    bestByDocument[candidate.DocId] = candidate.Distance;
                }
            }
        }
    }

    private List<(int DocId, float Distance)> ScanMetricTopK(
        ReadOnlySpan<float> query,
        PreparedBbqQuery? preparedQuery,
        int topK,
        IBitSet? allowList,
        IBitSet? postFilterMask,
        out int nodesVisited)
    {
        var candidates = new List<(int DocId, float Distance)>(Math.Min(NodeCount, topK));
        nodesVisited = 0;
        foreach (int docId in GetNodesAtLevel(0))
        {
            if (!_vectors.HasVector(docId))
                continue;

            nodesVisited++;
            if (allowList is not null && !allowList.Contains(docId)
                || postFilterMask is not null && !postFilterMask.Contains(docId))
            {
                continue;
            }

            candidates.Add((docId, QueryDistance(query, preparedQuery, docId)));
        }

        candidates.Sort(static (left, right) =>
        {
            int distanceOrder = left.Distance.CompareTo(right.Distance);
            return distanceOrder != 0 ? distanceOrder : left.DocId.CompareTo(right.DocId);
        });
        if (candidates.Count > topK)
            candidates.RemoveRange(topK, candidates.Count - topK);
        return candidates;
    }
}

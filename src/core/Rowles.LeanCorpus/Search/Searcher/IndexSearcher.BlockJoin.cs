namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private TopDocs ExecuteBlockJoinQuery(BlockJoinQuery bjq, int topN, ISideCollector? sideCollector = null,
        SearchStop? stop = null, bool expansionLimitsValidated = false)
    {
        // Child matching below bypasses the generic precompute path, so admit bounded prefix,
        // wildcard and regexp children here, before any child postings are visited.
        if (!expansionLimitsValidated)
            ValidateExpansionLimits(bjq, stop is null ? null : stop.Cancellation.ThrowIfCancellationRequested);

        var collector = new TopNCollector(topN, sideCollector);
        foreach (var reader in _readers)
        {
            if (stop?.Check() == true)
                break;
            ExecuteBlockJoinOnSegment(bjq, reader, ref collector);
        }

        var results = collector.ToTopDocs();
        return stop is null ? results : stop.Mark(results);
    }

    /// <summary>
    /// Matches one segment's live children and collects each live parent once. Both the top-level
    /// block-join route and nested clauses use this matcher, so they share one child interpretation.
    /// </summary>
    private void ExecuteBlockJoinOnSegment(BlockJoinQuery bjq, SegmentReader reader, ref TopNCollector collector)
    {
        using var queryLease = reader.AcquireQueryLease();
        collector.SetSideCollectorContext(reader);
        int docBase = reader.DocBase;
        var pbs = reader.GetParentBitSet();
        if (pbs is null) return;

        float boost = bjq.Boost;

        // Block join children are contiguous before their parent, so parents
        // are encountered in non-decreasing docId order. A simple lastParent
        // check replaces the BitArray(MaxDoc) dedup at zero allocation cost.
        int lastParent = -1;

        if (bjq.ChildQuery is TermQuery tq)
        {
            // Fast path: stream PostingsEnum directly
            var qt = string.Concat(tq.Field, "\x00", tq.Term);
            using var pe = reader.GetPostingsEnum(qt);
            while (pe.MoveNextUnchecked(out int childDocId, out _))
            {
                if (!reader.IsLive(childDocId) || pbs.IsParent(childDocId)) continue;
                int parentLocal = pbs.NextParent(childDocId + 1);
                if (parentLocal >= 0 && parentLocal != lastParent)
                {
                    lastParent = parentLocal;
                    if (reader.IsLive(parentLocal))
                        collector.Collect(docBase + parentLocal, boost);
                }
            }
            return;
        }

        // General path: collect matching child doc IDs into a lightweight
        // BitArray instead of materialising a TopNCollector(MaxDoc).
        var childBits = new System.Collections.BitArray(reader.MaxDoc);
        CollectChildDocsIntoBitArray(bjq.ChildQuery, reader, childBits);

        for (int docId = 0; docId < reader.MaxDoc; docId++)
        {
            if (!childBits[docId] || !reader.IsLive(docId)) continue;
            if (pbs.IsParent(docId)) continue;
            int parentLocal = pbs.NextParent(docId + 1);
            if (parentLocal >= 0 && parentLocal != lastParent)
            {
                lastParent = parentLocal;
                if (reader.IsLive(parentLocal))
                    collector.Collect(docBase + parentLocal, boost);
            }
        }
    }

    /// <summary>Collects matching doc IDs for a child query into a BitArray (doc-ID-only, no scores).</summary>
    private void CollectChildDocsIntoBitArray(Query query, SegmentReader reader,
        System.Collections.BitArray bits)
    {
        switch (query)
        {
            case TermQuery tq:
                {
                    var qt = string.Concat(tq.Field, "\x00", tq.Term);
                    using var pe = reader.GetPostingsEnum(qt);
                    while (pe.MoveNextUnchecked(out int docId, out _))
                    {
                        if (reader.IsLive(docId))
                            bits[docId] = true;
                    }
                    break;
                }
            case BooleanQuery bq:
                CollectChildBooleanIntoBitArray(bq, reader, bits);
                break;
            default:
                {
                    // Fallback for complex child queries: full query execution
                    var globalDFs = PrecomputeGlobalDocFreqs(query);
                    var segCollector = new TopNCollector(Math.Max(reader.MaxDoc, 1));
                    ExecuteQuery(query, reader, globalDFs, ref segCollector);
                    int docBase = reader.DocBase;
                    var childDocs = segCollector.ToTopDocs();
                    foreach (var sd in childDocs.ScoreDocs)
                        bits[sd.DocId - docBase] = true;
                    break;
                }
        }
    }

    /// <summary>
    /// Applies general Boolean matching to block-join children: Must clauses intersect, MustNot
    /// clauses exclude, and Should clauses are counted per child. With Must present, Should clauses
    /// are optional unless a positive minimum is set; without Must, at least
    /// <c>max(1, MinimumNumberShouldMatch)</c> must match. Pure-negative Booleans match nothing.
    /// </summary>
    private void CollectChildBooleanIntoBitArray(BooleanQuery bq, SegmentReader reader,
        System.Collections.BitArray bits)
    {
        int length = bits.Length;
        System.Collections.BitArray? mustResult = null;
        System.Collections.BitArray? scratch = null;
        int shouldCount = 0;
        foreach (var clause in bq.Clauses)
        {
            if (clause.Occur == Occur.Should)
            {
                shouldCount++;
                continue;
            }
            if (clause.Occur != Occur.Must)
                continue;

            if (mustResult is null)
            {
                mustResult = new System.Collections.BitArray(length);
                CollectChildDocsIntoBitArray(clause.Query, reader, mustResult);
            }
            else
            {
                scratch ??= new System.Collections.BitArray(length);
                scratch.SetAll(false);
                CollectChildDocsIntoBitArray(clause.Query, reader, scratch);
                mustResult.And(scratch);
            }
        }

        int minimum = bq.MinimumNumberShouldMatch;
        if (mustResult is null)
        {
            if (shouldCount == 0)
                return;
            minimum = Math.Max(1, minimum);
        }

        // Without Must, minimum is at least 1 here, so this branch always has a Must result.
        System.Collections.BitArray result;
        if (minimum <= 0 && mustResult is not null)
        {
            result = mustResult;
        }
        else if (minimum > shouldCount)
        {
            return;
        }
        else if (minimum == 1)
        {
            var anyShould = new System.Collections.BitArray(length);
            foreach (var clause in bq.Clauses)
            {
                if (clause.Occur != Occur.Should) continue;
                scratch ??= new System.Collections.BitArray(length);
                scratch.SetAll(false);
                CollectChildDocsIntoBitArray(clause.Query, reader, scratch);
                anyShould.Or(scratch);
            }
            result = mustResult is null ? anyShould : mustResult.And(anyShould);
        }
        else
        {
            var counts = new int[length];
            foreach (var clause in bq.Clauses)
            {
                if (clause.Occur != Occur.Should) continue;
                scratch ??= new System.Collections.BitArray(length);
                scratch.SetAll(false);
                CollectChildDocsIntoBitArray(clause.Query, reader, scratch);
                for (int docId = 0; docId < length; docId++)
                {
                    if (scratch[docId])
                        counts[docId]++;
                }
            }

            result = new System.Collections.BitArray(length);
            for (int docId = 0; docId < length; docId++)
            {
                if (counts[docId] >= minimum && (mustResult is null || mustResult[docId]))
                    result[docId] = true;
            }
        }

        foreach (var clause in bq.Clauses)
        {
            if (clause.Occur != Occur.MustNot) continue;
            scratch ??= new System.Collections.BitArray(length);
            scratch.SetAll(false);
            CollectChildDocsIntoBitArray(clause.Query, reader, scratch);
            result.And(scratch.Not());
        }

        bits.Or(result);
    }
}

using System.Buffers;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private static void ExecuteMultiPhraseQuery(MultiPhraseQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (query.TermGroups.Count == 0)
            return;
        if (TryExecuteTwoSlotMultiPhraseQuery(query, reader, ref collector))
            return;

        var perGroupPositions = new List<Dictionary<int, int[]>>(query.TermGroups.Count);
        HashSet<int>? candidateDocs = null;

        foreach (var group in query.TermGroups)
        {
            var positionsByDoc = new Dictionary<int, List<int>>();
            foreach (var term in group)
            {
                using var postings = reader.GetPostingsEnumWithPositions(string.Concat(query.Field, "\x00", term));
                while (postings.MoveNext())
                {
                    int docId = postings.DocId;
                    if (!reader.IsLive(docId))
                        continue;

                    var positions = postings.GetCurrentPositions();
                    if (positions.IsEmpty)
                        continue;

                    if (!positionsByDoc.TryGetValue(docId, out var docPositions))
                    {
                        docPositions = [];
                        positionsByDoc[docId] = docPositions;
                    }

                    for (int i = 0; i < positions.Length; i++)
                        docPositions.Add(positions[i]);
                }
            }

            if (positionsByDoc.Count == 0)
                return;

            var compacted = new Dictionary<int, int[]>(positionsByDoc.Count);
            foreach (var (docId, docPositions) in positionsByDoc)
            {
                docPositions.Sort();
                compacted[docId] = docPositions.Distinct().ToArray();
            }

            candidateDocs ??= new HashSet<int>(compacted.Keys);
            candidateDocs.IntersectWith(compacted.Keys);
            if (candidateDocs.Count == 0)
                return;

            perGroupPositions.Add(compacted);
        }

        int[] expectedPositions = query.Positions.ToArray();
        int docBase = reader.DocBase;
        float baseScore = query.Boost != 1.0f ? query.Boost : 1.0f; // NOSONAR: S1244, exactly 1 means no boost.
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);

        foreach (int docId in candidateDocs!)
        {
            var slotPositions = new int[perGroupPositions.Count][];
            for (int i = 0; i < perGroupPositions.Count; i++)
                slotPositions[i] = perGroupPositions[i][docId];

            if (HasMultiPhrasePositionsWithinSlop(slotPositions, expectedPositions, query.Slop))
                collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, baseScore));
        }
    }

    private static bool TryExecuteTwoSlotMultiPhraseQuery(MultiPhraseQuery query, SegmentReader reader, ref TopNCollector collector)
    {
        if (query.TermGroups.Count != 2 || query.Positions.Count != 2)
            return false;

        var group0 = query.TermGroups[0];
        var group1 = query.TermGroups[1];
        var postings0 = new PostingsEnum[group0.Count];
        var postings1 = new PostingsEnum[group1.Count];
        var docs0 = new int[group0.Count];
        var docs1 = new int[group1.Count];
        var positions0 = new List<int>();
        var positions1 = new List<int>();

        try
        {
            if (!InitialiseMultiPhraseGroup(query.Field, group0, reader, postings0, docs0) ||
                !InitialiseMultiPhraseGroup(query.Field, group1, reader, postings1, docs1))
            {
                return true;
            }

            int docBase = reader.DocBase;
            int expectedDelta = query.Positions[1] - query.Positions[0];
            int slop = query.Slop;
            float score = query.Boost != 1.0f ? query.Boost : 1.0f; // NOSONAR: S1244, exactly 1 means no boost.
            reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
            bool hasDeletions = reader.HasDeletions;

            int doc0 = GetCurrentGroupDoc(docs0);
            int doc1 = GetCurrentGroupDoc(docs1);
            while (doc0 != int.MaxValue && doc1 != int.MaxValue)
            {
                if (doc0 < doc1)
                {
                    AdvanceMultiPhraseGroup(postings0, docs0, doc0);
                    doc0 = GetCurrentGroupDoc(docs0);
                    continue;
                }

                if (doc1 < doc0)
                {
                    AdvanceMultiPhraseGroup(postings1, docs1, doc1);
                    doc1 = GetCurrentGroupDoc(docs1);
                    continue;
                }

                int docId = doc0;
                if (!hasDeletions || reader.IsLive(docId))
                {
                    CollectMultiPhraseGroupPositions(postings0, docs0, docId, positions0);
                    CollectMultiPhraseGroupPositions(postings1, docs1, docId, positions1);
                    if (HasTwoSlotMultiPhrasePositionsWithinSlop(positions0, positions1, expectedDelta, slop))
                        collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
                }

                AdvanceMultiPhraseGroup(postings0, docs0, docId);
                AdvanceMultiPhraseGroup(postings1, docs1, docId);
                doc0 = GetCurrentGroupDoc(docs0);
                doc1 = GetCurrentGroupDoc(docs1);
            }

            return true;
        }
        finally
        {
            DisposePostings(postings0);
            DisposePostings(postings1);
        }
    }

    private static bool InitialiseMultiPhraseGroup(string field, IReadOnlyList<string> terms, SegmentReader reader,
        PostingsEnum[] postings, int[] currentDocs)
    {
        bool anyTermHasDocs = false;
        for (int i = 0; i < terms.Count; i++)
        {
            postings[i] = reader.GetPostingsEnumWithPositions(string.Concat(field, "\x00", terms[i]));
            if (postings[i].MoveNext())
            {
                currentDocs[i] = postings[i].DocId;
                anyTermHasDocs = true;
            }
            else
            {
                currentDocs[i] = int.MaxValue;
            }
        }

        return anyTermHasDocs;
    }

    private static int GetCurrentGroupDoc(int[] currentDocs)
    {
        int docId = int.MaxValue;
        for (int i = 0; i < currentDocs.Length; i++)
        {
            if (currentDocs[i] < docId)
                docId = currentDocs[i];
        }

        return docId;
    }

    private static void AdvanceMultiPhraseGroup(PostingsEnum[] postings, int[] currentDocs, int docId)
    {
        for (int i = 0; i < postings.Length; i++)
        {
            if (currentDocs[i] == docId)
                currentDocs[i] = postings[i].MoveNext() ? postings[i].DocId : int.MaxValue;
        }
    }

    private static void CollectMultiPhraseGroupPositions(PostingsEnum[] postings, int[] currentDocs, int docId, List<int> positions)
    {
        positions.Clear();
        for (int i = 0; i < postings.Length; i++)
        {
            if (currentDocs[i] != docId)
                continue;

            var currentPositions = postings[i].GetCurrentPositions();
            for (int j = 0; j < currentPositions.Length; j++)
                positions.Add(currentPositions[j]);
        }

        positions.Sort();
    }

    private static bool HasTwoSlotMultiPhrasePositionsWithinSlop(List<int> positions0, List<int> positions1,
        int expectedDelta, int slop)
    {
        int j = 0;
        int? previous0 = null;
        for (int i = 0; i < positions0.Count; i++)
        {
            int pos0 = positions0[i];
            if (previous0 == pos0)
                continue;
            previous0 = pos0;

            int lower = Math.Max(pos0, pos0 + expectedDelta - slop);
            int upper = pos0 + expectedDelta + slop;
            while (j < positions1.Count && positions1[j] < lower)
                j++;
            if (j >= positions1.Count)
                return false;
            if (positions1[j] <= upper)
                return true;
        }

        return false;
    }

    private static bool HasMultiPhrasePositionsWithinSlop(IReadOnlyList<int[]> slotPositions, IReadOnlyList<int> expectedPositions, int slop)
    {
        if (slotPositions.Count == 0)
            return false;
        if (slotPositions.Count == 1)
            return slotPositions[0].Length > 0;

        var selected = new int[slotPositions.Count];

        return SelectPosition(0);

        bool SelectPosition(int slotIndex)
        {
            var positions = slotPositions[slotIndex];
            for (int i = 0; i < positions.Length; i++)
            {
                int candidate = positions[i];
                if (slotIndex > 0 && candidate < selected[slotIndex - 1])
                    continue;

                selected[slotIndex] = candidate;
                if (slotIndex + 1 == slotPositions.Count)
                {
                    int totalDeviation = 0;
                    for (int j = 1; j < slotPositions.Count; j++)
                    {
                        int expectedDelta = expectedPositions[j] - expectedPositions[j - 1];
                        int actualDelta = selected[j] - selected[j - 1];
                        totalDeviation += Math.Abs(actualDelta - expectedDelta);
                        if (totalDeviation > slop)
                            goto NextCandidate;
                    }

                    return true;
                }

                if (SelectPosition(slotIndex + 1))
                    return true;

            NextCandidate:
                ;
            }

            return false;
        }
    }
}

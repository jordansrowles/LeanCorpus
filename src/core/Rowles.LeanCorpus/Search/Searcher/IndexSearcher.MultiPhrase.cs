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

        // Document-at-a-time intersection of the slot groups, as in the two-slot path, with one
        // reusable position list per slot instead of per-document dictionaries.
        int groupCount = query.TermGroups.Count;
        var postings = new PostingsEnum[groupCount][];
        var currentDocs = new int[groupCount][];
        var groupDocs = new int[groupCount];
        var slotPositions = new List<int>[groupCount];
        for (int g = 0; g < groupCount; g++)
        {
            postings[g] = new PostingsEnum[query.TermGroups[g].Count];
            currentDocs[g] = new int[query.TermGroups[g].Count];
            slotPositions[g] = [];
        }

        try
        {
            for (int g = 0; g < groupCount; g++)
            {
                if (!InitialiseMultiPhraseGroup(query.Field, query.TermGroups[g], reader, postings[g], currentDocs[g]))
                    return;
                groupDocs[g] = GetCurrentGroupDoc(currentDocs[g]);
            }

            int[] expectedPositions = query.Positions.ToArray();
            int docBase = reader.DocBase;
            float baseScore = query.Boost != 1.0f ? query.Boost : 1.0f; // NOSONAR: S1244, exactly 1 means no boost.
            reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
            bool hasDeletions = reader.HasDeletions;

            while (true)
            {
                int target = groupDocs[0];
                bool aligned = true;
                for (int g = 1; g < groupCount; g++)
                {
                    if (groupDocs[g] != target)
                        aligned = false;
                    if (groupDocs[g] > target)
                        target = groupDocs[g];
                }

                if (target == int.MaxValue)
                    return;

                if (!aligned)
                {
                    for (int g = 0; g < groupCount; g++)
                    {
                        while (groupDocs[g] < target)
                        {
                            AdvanceMultiPhraseGroup(postings[g], currentDocs[g], groupDocs[g]);
                            groupDocs[g] = GetCurrentGroupDoc(currentDocs[g]);
                        }
                    }

                    continue;
                }

                int docId = target;
                if (!hasDeletions || reader.IsLive(docId))
                {
                    bool everySlotHasPositions = true;
                    for (int g = 0; g < groupCount; g++)
                    {
                        CollectMultiPhraseGroupPositions(postings[g], currentDocs[g], docId, slotPositions[g]);
                        RemoveAdjacentDuplicates(slotPositions[g]);
                        if (slotPositions[g].Count == 0)
                        {
                            everySlotHasPositions = false;
                            break;
                        }
                    }

                    if (everySlotHasPositions
                        && HasMultiPhrasePositionsWithinSlop(slotPositions, expectedPositions, query.Slop))
                        collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, baseScore));
                }

                for (int g = 0; g < groupCount; g++)
                {
                    AdvanceMultiPhraseGroup(postings[g], currentDocs[g], docId);
                    groupDocs[g] = GetCurrentGroupDoc(currentDocs[g]);
                }
            }
        }
        finally
        {
            for (int g = 0; g < groupCount; g++)
                DisposePostings(postings[g]);
        }
    }

    private static void RemoveAdjacentDuplicates(List<int> sortedPositions)
    {
        int write = 0;
        for (int read = 0; read < sortedPositions.Count; read++)
        {
            if (write == 0 || sortedPositions[read] != sortedPositions[write - 1])
                sortedPositions[write++] = sortedPositions[read];
        }

        sortedPositions.RemoveRange(write, sortedPositions.Count - write);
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

    private static bool HasMultiPhrasePositionsWithinSlop(List<int>[] slotPositions, int[] expectedPositions, int slop)
    {
        if (slotPositions.Length == 0)
            return false;
        if (slotPositions.Length == 1)
            return slotPositions[0].Count > 0;

        var selected = new int[slotPositions.Length];

        return SelectPosition(0);

        bool SelectPosition(int slotIndex)
        {
            var positions = slotPositions[slotIndex];
            for (int i = 0; i < positions.Count; i++)
            {
                int candidate = positions[i];
                if (slotIndex > 0 && candidate < selected[slotIndex - 1])
                    continue;

                selected[slotIndex] = candidate;
                if (slotIndex + 1 == slotPositions.Length)
                {
                    int totalDeviation = 0;
                    for (int j = 1; j < slotPositions.Length; j++)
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

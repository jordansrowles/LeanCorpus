using System.Runtime.InteropServices;
using Rowles.LeanCorpus.Store;
namespace Rowles.LeanCorpus.Codecs.Hnsw;

internal sealed partial class HnswGraph
{
    /// <summary>
    /// Frozen (read-only) adjacency for a single level. Replaces
    /// <c>Dictionary&lt;int, int[]&gt;</c> with parallel sorted arrays
    /// for cache-friendly sequential access during search.
    /// </summary>
    internal abstract class ReadOnlyLevel
    {
        internal abstract int Count { get; }

        internal abstract bool ContainsNode(int docId);

        internal abstract ReadOnlySpan<int> GetNeighbours(int docId);

        internal abstract int[] NodeIds { get; }
    }

    internal sealed class FrozenLevel : ReadOnlyLevel
    {
        private readonly int[] _sortedDocIds;
        private readonly int[][] _neighbourArrays;

        internal FrozenLevel(int[] sortedDocIds, int[][] neighbourArrays)
        {
            _sortedDocIds = sortedDocIds;
            _neighbourArrays = neighbourArrays;
        }

        internal override int Count => _sortedDocIds.Length;

        /// <summary>Binary search for cache-friendly O(log N) lookup.</summary>
        internal override bool ContainsNode(int docId)
            => Array.BinarySearch(_sortedDocIds, docId) >= 0;

        internal override ReadOnlySpan<int> GetNeighbours(int docId)
        {
            int idx = Array.BinarySearch(_sortedDocIds, docId);
            return idx >= 0 ? _neighbourArrays[idx] : ReadOnlySpan<int>.Empty;
        }

        /// <summary>Sorted doc IDs at this level — used by the writer.</summary>
        internal override int[] NodeIds => _sortedDocIds;

        /// <summary>Creates a <c>Dictionary&lt;int, int[]&gt;</c> from this level.</summary>
        internal Dictionary<int, int[]> ToDictionary()
        {
            var dict = new Dictionary<int, int[]>(_sortedDocIds.Length);
            for (int i = 0; i < _sortedDocIds.Length; i++)
                dict[_sortedDocIds[i]] = _neighbourArrays[i];
            return dict;
        }

        /// <summary>Builds a <see cref="FrozenLevel"/> from a mutable dictionary, sorting by doc ID.</summary>
        internal static FrozenLevel FromMutable(Dictionary<int, List<int>> mutable)
        {
            var docIds = new int[mutable.Count];
            var neighbourArrays = new int[mutable.Count][];
            int i = 0;
            foreach (var (docId, neighbours) in mutable)
            {
                docIds[i] = docId;
                neighbourArrays[i] = neighbours.ToArray();
                i++;
            }
            Array.Sort(docIds, neighbourArrays);
            return new FrozenLevel(docIds, neighbourArrays);
        }
    }

    /// <summary>Read-only adjacency backed by a retained, bounded codec-body input.</summary>
    internal sealed class MappedLevel : ReadOnlyLevel
    {
        private readonly IndexInput _input;
        private readonly int[] _sortedDocIds;
        private readonly long[] _neighbourOffsets;
        private readonly int[] _neighbourCounts;

        internal MappedLevel(
            IndexInput input,
            int[] sortedDocIds,
            long[] neighbourOffsets,
            int[] neighbourCounts)
        {
            _input = input;
            _sortedDocIds = sortedDocIds;
            _neighbourOffsets = neighbourOffsets;
            _neighbourCounts = neighbourCounts;
        }

        internal override int Count => _sortedDocIds.Length;

        internal override bool ContainsNode(int docId)
            => Array.BinarySearch(_sortedDocIds, docId) >= 0;

        internal override ReadOnlySpan<int> GetNeighbours(int docId)
        {
            int index = Array.BinarySearch(_sortedDocIds, docId);
            if (index < 0 || _neighbourCounts[index] == 0)
                return ReadOnlySpan<int>.Empty;

            long position = _neighbourOffsets[index];
            int byteCount = checked(_neighbourCounts[index] * sizeof(int));
            return MemoryMarshal.Cast<byte, int>(_input.BorrowSpan(byteCount, ref position));
        }

        internal override int[] NodeIds => _sortedDocIds;
    }
}

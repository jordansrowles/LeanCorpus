using System.Collections;
using System.Numerics;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>The documents that have a value in a column, one bit each. They are listed in rising order.</summary>
internal sealed class DocumentPresence(int documentCount) : IReadOnlyCollection<int>
{
    private readonly ulong[] _words = new ulong[(documentCount + 63L) / 64];

    /// <summary>Gets the number of documents that have a value.</summary>
    public int Count { get; private set; }

    internal void Add(int documentId)
    {
        ref ulong word = ref _words[documentId >> 6];
        ulong bit = 1UL << (documentId & 63);
        if ((word & bit) != 0)
            return;
        word |= bit;
        Count++;
    }

    internal bool Contains(int documentId) => (_words[documentId >> 6] & (1UL << (documentId & 63))) != 0;

    public IEnumerator<int> GetEnumerator()
    {
        for (int i = 0; i < _words.Length; i++)
        {
            for (ulong word = _words[i]; word != 0; word &= word - 1)
                yield return (i << 6) + BitOperations.TrailingZeroCount(word);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

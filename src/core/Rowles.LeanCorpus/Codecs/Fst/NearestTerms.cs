using System.Runtime.InteropServices;
using System.Text;

namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// Keeps the terms with the fewest edits, up to a limit. Terms must be added in the order of their UTF-8 bytes. With
/// the same number of edits, the earlier term is kept.
/// </summary>
internal sealed class NearestTerms(int maxEdits, int limit)
{
    // One list for each number of edits. The terms of a list are in order, so the last one is the first to go.
    private readonly List<Match>?[] _byEdits = new List<Match>?[maxEdits + 1];
    private int _count;
    private int _added;
    private int _mostEdits;

    /// <summary>
    /// A new term is only kept with fewer edits than this. While there is room, that is one more than the most edits allowed.
    /// </summary>
    internal int EditsToBeat { get; private set; } = limit > 0 ? maxEdits + 1 : 0;

    internal void Add(ReadOnlySpan<byte> term, long offset, int edits)
    {
        if (edits >= EditsToBeat)
            return;
        if (_count == limit)
        {
            var worst = _byEdits[_mostEdits]!;
            worst.RemoveAt(worst.Count - 1);
            _count--;
        }

        (_byEdits[edits] ??= []).Add(new Match(Encoding.UTF8.GetString(term), offset, _added++));
        _count++;
        _mostEdits = Math.Max(_mostEdits, edits);
        if (_count == limit)
        {
            while (_byEdits[_mostEdits] is not { Count: > 0 })
                _mostEdits--;
            EditsToBeat = _mostEdits;
        }
    }

    /// <summary>Returns the kept terms in the order in which they were added.</summary>
    internal List<(string Term, long Offset, int Distance)> ToList()
    {
        var orders = new int[_count];
        var terms = new List<(string Term, long Offset, int Distance)>(_count);
        for (int edits = 0; edits < _byEdits.Length; edits++)
        {
            foreach (var match in CollectionsMarshal.AsSpan(_byEdits[edits]))
            {
                orders[terms.Count] = match.Order;
                terms.Add((match.Term, match.Offset, edits));
            }
        }

        orders.AsSpan().Sort(CollectionsMarshal.AsSpan(terms));
        return terms;
    }

    private readonly record struct Match(string Term, long Offset, int Order);
}

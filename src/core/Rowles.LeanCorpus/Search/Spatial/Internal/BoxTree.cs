namespace Rowles.LeanCorpus.Search.Spatial.Internal;

/// <summary>
/// Finds which boxes of a list touch, without comparing every pair. Neighbours in the list should be near each other,
/// as the sides of a ring are.
/// </summary>
internal sealed class BoxTree
{
    // A complete binary tree: node n has children 2n and 2n + 1, and the boxes are the leaves from _leafStart.
    private readonly SpatialEnvelope[] _nodes;
    private readonly int _leafStart;
    private readonly int _count;

    private static readonly SpatialEnvelope Nothing = new(
        double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity);

    internal BoxTree(int count, Func<int, SpatialEnvelope> box)
    {
        _count = count;
        _leafStart = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(count, 1));
        _nodes = new SpatialEnvelope[2 * _leafStart];
        for (int i = 0; i < _leafStart; i++)
            _nodes[_leafStart + i] = i < count ? box(i) : Nothing;
        for (int node = _leafStart - 1; node > 0; node--)
        {
            SpatialEnvelope left = _nodes[2 * node], right = _nodes[2 * node + 1];
            _nodes[node] = new SpatialEnvelope(
                Math.Min(left.MinX, right.MinX), Math.Min(left.MinY, right.MinY),
                Math.Max(left.MaxX, right.MaxX), Math.Max(left.MaxY, right.MaxY));
        }
    }

    internal SpatialEnvelope Bounds => _nodes[1];

    /// <summary>A tree of the boxes around the sides of a ring. Side <c>i</c> goes from corner <c>i</c> to the next one.</summary>
    internal static BoxTree OfSides(int cornerCount, Func<int, (double X, double Y)> corner)
        => new(cornerCount, side =>
        {
            var (x, y) = corner(side);
            var (nextX, nextY) = corner((side + 1) % cornerCount);
            return new SpatialEnvelope(Math.Min(x, nextX), Math.Min(y, nextY), Math.Max(x, nextX), Math.Max(y, nextY));
        });

    /// <summary>Whether <paramref name="matches"/> is true for any two different boxes that touch. The first is the earlier one.</summary>
    internal bool AnyPair(Func<int, int, bool> matches)
    {
        var pending = new Stack<(int First, int Second)>();
        pending.Push((1, 1));
        while (pending.TryPop(out var pair))
        {
            var (first, second) = pair;
            if (first == second)
            {
                if (first >= _leafStart)
                    continue;
                pending.Push((2 * first, 2 * first));
                pending.Push((2 * first + 1, 2 * first + 1));
                pending.Push((2 * first, 2 * first + 1));
            }
            else if (_nodes[first].Intersects(_nodes[second]))
            {
                // Both nodes are on the same level.
                if (first >= _leafStart)
                {
                    if (matches(first - _leafStart, second - _leafStart))
                        return true;
                    continue;
                }

                for (int i = 0; i < 4; i++)
                    pending.Push((2 * first + (i & 1), 2 * second + (i >> 1)));
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="matches"/> is true for a box of this tree and one of another that touch.</summary>
    internal bool AnyPair(BoxTree other, Func<int, int, bool> matches)
    {
        for (int i = 0; i < other._count; i++)
        {
            foreach (int found in Touching(other._nodes[other._leafStart + i]))
            {
                if (matches(found, i))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Finds the boxes that touch <paramref name="area"/>.</summary>
    internal IEnumerable<int> Touching(SpatialEnvelope area)
    {
        var pending = new Stack<int>();
        pending.Push(1);
        while (pending.TryPop(out int node))
        {
            if (!_nodes[node].Intersects(area))
                continue;
            if (node >= _leafStart)
            {
                yield return node - _leafStart;
                continue;
            }

            pending.Push(2 * node);
            pending.Push(2 * node + 1);
        }
    }

    /// <summary>
    /// Whether a point is inside a ring, for a tree of its sides. <paramref name="crosses"/> says whether a side crosses
    /// the line from the point to the right.
    /// </summary>
    internal bool IsInside(double x, double y, Func<int, bool> crosses)
    {
        bool inside = false;
        foreach (int side in Touching(new SpatialEnvelope(x, y, double.PositiveInfinity, y)))
        {
            if (crosses(side))
                inside = !inside;
        }

        return inside;
    }
}

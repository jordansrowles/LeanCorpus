using System.Buffers;
using System.Collections;

namespace Rowles.LeanCorpus.Util;

/// <summary>
/// Compressed bitmap supporting efficient set operations on document IDs.
/// Uses three container types that auto-convert based on cardinality:
/// <list type="bullet">
///   <item>Array container (sorted ushort[], for ≤4096 values per 64K chunk)</item>
///   <item>Bitmap container (1024-element ulong[], for &gt;4096 values per 64K chunk)</item>
///   <item>Run container (pairs of [start, length], for consecutive runs)</item>
/// </list>
/// </summary>
public sealed partial class RoaringBitmap : IEnumerable<int>
{
    private const int ArrayTooBitmapThreshold = 4096;
    private const int BitmapToArrayThreshold = 4096;

    private ushort[] _keys;
    private Container[] _containers;
    private int _size;
    private int _cardinality;

    /// <summary>Initialises a new, empty <see cref="RoaringBitmap"/>.</summary>
    public RoaringBitmap()
    {
        _keys = new ushort[4];
        _containers = new Container[4];
        _size = 0;
        _cardinality = 0;
    }

    /// <summary>Gets the total number of set bits (document IDs) in this bitmap.</summary>
    public int Cardinality => _cardinality;

    /// <summary>Gets a value indicating whether this bitmap contains no set bits.</summary>
    public bool IsEmpty => _cardinality == 0;

    /// <summary>Adds the specified document ID to the bitmap. Has no effect if already present.</summary>
    /// <param name="docId">The document ID to set.</param>
    public void Add(int docId)
    {
        ushort hi = (ushort)(docId >>> 16);
        ushort lo = (ushort)(docId & 0xFFFF);

        int idx = FindKey(hi);
        if (idx >= 0)
        {
            int oldCard = _containers[idx].Cardinality;
            _containers[idx] = _containers[idx].Add(lo);
            _cardinality += _containers[idx].Cardinality - oldCard;
        }
        else
        {
            idx = ~idx;
            InsertNewContainer(idx, hi, new ArrayContainer(lo));
            _cardinality++;
        }
    }

    /// <summary>Adds all document IDs in the range [<paramref name="start"/>, <paramref name="end"/>) to the bitmap.</summary>
    /// <param name="start">The inclusive start of the range.</param>
    /// <param name="end">The exclusive end of the range.</param>
    public void AddRange(int start, int end)
    {
        for (int docId = start; docId < end; docId++)
            Add(docId);
    }

    /// <summary>Returns <see langword="true"/> if the specified document ID is set in this bitmap.</summary>
    /// <param name="docId">The document ID to test.</param>
    /// <returns><see langword="true"/> if the bit is set; otherwise, <see langword="false"/>.</returns>
    public bool Contains(int docId)
    {
        ushort hi = (ushort)(docId >>> 16);
        ushort lo = (ushort)(docId & 0xFFFF);
        int idx = FindKey(hi);
        return idx >= 0 && _containers[idx].Contains(lo);
    }

    /// <summary>Removes the specified document ID from the bitmap.</summary>
    /// <param name="docId">The document ID to clear.</param>
    /// <returns><see langword="true"/> if the bit was set and has been cleared; otherwise, <see langword="false"/>.</returns>
    public bool Remove(int docId)
    {
        ushort hi = (ushort)(docId >>> 16);
        ushort lo = (ushort)(docId & 0xFFFF);
        int idx = FindKey(hi);
        if (idx < 0) return false;

        int oldCard = _containers[idx].Cardinality;
        _containers[idx] = _containers[idx].Remove(lo);
        int newCard = _containers[idx].Cardinality;

        if (newCard < oldCard)
        {
            _cardinality -= (oldCard - newCard);
            if (newCard == 0)
                RemoveContainerAt(idx);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Scans all containers and converts those with consecutive runs to RunContainers
    /// where this would use less memory.
    /// </summary>
    public void OptimiseRuns()
    {
        for (int i = 0; i < _size; i++)
        {
            if (_containers[i] is ArrayContainer ac)
            {
                var rc = TryConvertToRun(ac);
                if (rc != null)
                    _containers[i] = rc;
            }
            else if (_containers[i] is BitmapContainer bc)
            {
                var rc = TryConvertBitmapToRun(bc);
                if (rc != null)
                    _containers[i] = rc;
            }
        }
    }

    /// <inheritdoc/>
    public IEnumerator<int> GetEnumerator()
    {
        for (int i = 0; i < _size; i++)
        {
            int hi = _keys[i] << 16;
            foreach (ushort lo in _containers[i].Enumerate())
                yield return hi | lo;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    #region Set Operations

    /// <summary>Intersection: returns a new bitmap containing elements present in both a and b.</summary>
    public static RoaringBitmap And(RoaringBitmap a, RoaringBitmap b)
    {
        var result = new RoaringBitmap();
        int ia = 0, ib = 0;
        while (ia < a._size && ib < b._size)
        {
            if (a._keys[ia] < b._keys[ib]) { ia++; }
            else if (a._keys[ia] > b._keys[ib]) { ib++; }
            else
            {
                var c = ContainerAnd(a._containers[ia], b._containers[ib]);
                if (c.Cardinality > 0)
                {
                    result.InsertNewContainer(result._size, a._keys[ia], c);
                    result._cardinality += c.Cardinality;
                }
                ia++; ib++;
            }
        }
        return result;
    }

    /// <summary>Union: returns a new bitmap containing elements present in either a or b.</summary>
    public static RoaringBitmap Or(RoaringBitmap a, RoaringBitmap b)
    {
        var result = new RoaringBitmap();
        int ia = 0, ib = 0;
        while (ia < a._size && ib < b._size)
        {
            if (a._keys[ia] < b._keys[ib])
            {
                var c = CloneContainer(a._containers[ia]);
                result.InsertNewContainer(result._size, a._keys[ia], c);
                result._cardinality += c.Cardinality;
                ia++;
            }
            else if (a._keys[ia] > b._keys[ib])
            {
                var c = CloneContainer(b._containers[ib]);
                result.InsertNewContainer(result._size, b._keys[ib], c);
                result._cardinality += c.Cardinality;
                ib++;
            }
            else
            {
                var c = ContainerOr(a._containers[ia], b._containers[ib]);
                result.InsertNewContainer(result._size, a._keys[ia], c);
                result._cardinality += c.Cardinality;
                ia++; ib++;
            }
        }
        while (ia < a._size)
        {
            var c = CloneContainer(a._containers[ia]);
            result.InsertNewContainer(result._size, a._keys[ia], c);
            result._cardinality += c.Cardinality;
            ia++;
        }
        while (ib < b._size)
        {
            var c = CloneContainer(b._containers[ib]);
            result.InsertNewContainer(result._size, b._keys[ib], c);
            result._cardinality += c.Cardinality;
            ib++;
        }
        return result;
    }

    /// <summary>Difference: returns elements in a but not in b.</summary>
    public static RoaringBitmap AndNot(RoaringBitmap a, RoaringBitmap b)
    {
        var result = new RoaringBitmap();
        int ia = 0, ib = 0;
        while (ia < a._size && ib < b._size)
        {
            if (a._keys[ia] < b._keys[ib])
            {
                var c = CloneContainer(a._containers[ia]);
                result.InsertNewContainer(result._size, a._keys[ia], c);
                result._cardinality += c.Cardinality;
                ia++;
            }
            else if (a._keys[ia] > b._keys[ib])
            {
                ib++;
            }
            else
            {
                var c = ContainerAndNot(a._containers[ia], b._containers[ib]);
                if (c.Cardinality > 0)
                {
                    result.InsertNewContainer(result._size, a._keys[ia], c);
                    result._cardinality += c.Cardinality;
                }
                ia++; ib++;
            }
        }
        while (ia < a._size)
        {
            var c = CloneContainer(a._containers[ia]);
            result.InsertNewContainer(result._size, a._keys[ia], c);
            result._cardinality += c.Cardinality;
            ia++;
        }
        return result;
    }

    /// <summary>Symmetric difference: returns elements in either a or b but not both.</summary>
    public static RoaringBitmap Xor(RoaringBitmap a, RoaringBitmap b)
    {
        var result = new RoaringBitmap();
        int ia = 0, ib = 0;
        while (ia < a._size && ib < b._size)
        {
            if (a._keys[ia] < b._keys[ib])
            {
                var c = CloneContainer(a._containers[ia]);
                result.InsertNewContainer(result._size, a._keys[ia], c);
                result._cardinality += c.Cardinality;
                ia++;
            }
            else if (a._keys[ia] > b._keys[ib])
            {
                var c = CloneContainer(b._containers[ib]);
                result.InsertNewContainer(result._size, b._keys[ib], c);
                result._cardinality += c.Cardinality;
                ib++;
            }
            else
            {
                var c = ContainerXor(a._containers[ia], b._containers[ib]);
                if (c.Cardinality > 0)
                {
                    result.InsertNewContainer(result._size, a._keys[ia], c);
                    result._cardinality += c.Cardinality;
                }
                ia++; ib++;
            }
        }
        while (ia < a._size)
        {
            var c = CloneContainer(a._containers[ia]);
            result.InsertNewContainer(result._size, a._keys[ia], c);
            result._cardinality += c.Cardinality;
            ia++;
        }
        while (ib < b._size)
        {
            var c = CloneContainer(b._containers[ib]);
            result.InsertNewContainer(result._size, b._keys[ib], c);
            result._cardinality += c.Cardinality;
            ib++;
        }
        return result;
    }

    private static Container CloneContainer(Container c)
    {
        // Materialise values and rebuild to avoid sharing mutable state
        var values = c.Enumerate().ToArray();
        if (values.Length == 0) return new ArrayContainer();
        var ac = new ArrayContainer();
        Container result = ac;
        foreach (var v in values)
            result = result.Add(v);
        return result;
    }

    private static Container ContainerAnd(Container a, Container b)
    {
        // Both to bitmap for fast AND, or probe smaller into larger
        if (a is BitmapContainer ba && b is BitmapContainer bb)
            return BitmapBitmapAnd(ba, bb);

        // General: probe each element of the smaller set
        var (smaller, larger) = a.Cardinality <= b.Cardinality ? (a, b) : (b, a);
        var result = new ArrayContainer();
        Container r = result;
        foreach (var v in smaller.Enumerate())
        {
            if (larger.Contains(v))
                r = r.Add(v);
        }
        return r;
    }

    private static Container ContainerOr(Container a, Container b)
    {
        if (a is BitmapContainer ba && b is BitmapContainer bb)
            return BitmapBitmapOr(ba, bb);

        // General: add all from both
        Container r = new ArrayContainer();
        foreach (var v in a.Enumerate()) r = r.Add(v);
        foreach (var v in b.Enumerate()) r = r.Add(v);
        return r;
    }

    private static Container ContainerAndNot(Container a, Container b)
    {
        Container r = new ArrayContainer();
        foreach (var v in a.Enumerate())
        {
            if (!b.Contains(v))
                r = r.Add(v);
        }
        return r;
    }

    private static Container ContainerXor(Container a, Container b)
    {
        if (a is BitmapContainer ba && b is BitmapContainer bb)
            return BitmapBitmapXor(ba, bb);

        Container r = new ArrayContainer();
        foreach (var v in a.Enumerate())
        {
            if (!b.Contains(v)) r = r.Add(v);
        }
        foreach (var v in b.Enumerate())
        {
            if (!a.Contains(v)) r = r.Add(v);
        }
        return r;
    }

    private static Container BitmapBitmapAnd(BitmapContainer a, BitmapContainer b)
    {
        var bc = new BitmapContainer();
        for (int w = 0; w < 1024; w++)
            if ((a.GetWord(w) & b.GetWord(w)) != 0)
                bc.SetWord(w, a.GetWord(w) & b.GetWord(w));
        return bc.Cardinality <= BitmapToArrayThreshold ? ArrayContainer.FromBitmap(bc) : bc;
    }

    private static Container BitmapBitmapOr(BitmapContainer a, BitmapContainer b)
    {
        var bc = new BitmapContainer();
        for (int w = 0; w < 1024; w++)
            bc.SetWord(w, a.GetWord(w) | b.GetWord(w));
        return bc;
    }

    private static Container BitmapBitmapXor(BitmapContainer a, BitmapContainer b)
    {
        var bc = new BitmapContainer();
        for (int w = 0; w < 1024; w++)
            bc.SetWord(w, a.GetWord(w) ^ b.GetWord(w));
        return bc.Cardinality <= BitmapToArrayThreshold ? ArrayContainer.FromBitmap(bc) : bc;
    }

    #endregion

    #region Key management

    private int FindKey(ushort key)
    {
        return Array.BinarySearch(_keys, 0, _size, key);
    }

    private void InsertNewContainer(int index, ushort key, Container container)
    {
        if (_size == _keys.Length)
        {
            int newLen = _keys.Length * 2;
            Array.Resize(ref _keys, newLen);
            Array.Resize(ref _containers, newLen);
        }

        if (index < _size)
        {
            Array.Copy(_keys, index, _keys, index + 1, _size - index);
            Array.Copy(_containers, index, _containers, index + 1, _size - index);
        }

        _keys[index] = key;
        _containers[index] = container;
        _size++;
    }

    private void RemoveContainerAt(int index)
    {
        _size--;
        if (index < _size)
        {
            Array.Copy(_keys, index + 1, _keys, index, _size - index);
            Array.Copy(_containers, index + 1, _containers, index, _size - index);
        }
        _containers[_size] = null!;
    }

    #endregion

    #region Run conversion helpers

    private static RunContainer? TryConvertToRun(ArrayContainer ac)
    {
        if (ac.Cardinality < 4) return null;

        var values = ac.GetSortedValues();
        int runs = CountRuns(values);
        // RunContainer costs 4 bytes per run; ArrayContainer costs 2 bytes per value
        if (runs * 4 < values.Length * 2)
            return RunContainer.FromSortedValues(values);
        return null;
    }

    private static RunContainer? TryConvertBitmapToRun(BitmapContainer bc)
    {
        var values = bc.EnumerateAll().ToArray();
        int runs = CountRuns(values);
        // BitmapContainer is always 8KB; RunContainer is 4 bytes per run
        if (runs * 4 < 8192)
        {
            return RunContainer.FromSortedValues(values);
        }
        return null;
    }

    private static int CountRuns(ReadOnlySpan<ushort> sorted)
    {
        if (sorted.Length == 0) return 0;
        int runs = 1;
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] != sorted[i - 1] + 1)
                runs++;
        }
        return runs;
    }

    #endregion
}

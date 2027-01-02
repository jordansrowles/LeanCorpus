using System.Numerics;

namespace Rowles.LeanCorpus.Util;

public sealed partial class RoaringBitmap
{
    internal abstract class Container
    {
        public abstract int Cardinality { get; }
        public abstract bool Contains(ushort value);
        public abstract Container Add(ushort value);
        public abstract Container Remove(ushort value);
        public abstract IEnumerable<ushort> Enumerate();
    }

    internal sealed class ArrayContainer : Container
    {
        private ushort[] _values;
        private int _count;

        public ArrayContainer()
        {
            _values = new ushort[4];
            _count = 0;
        }

        public ArrayContainer(ushort initialValue)
        {
            _values = new ushort[4];
            _values[0] = initialValue;
            _count = 1;
        }

        internal ArrayContainer(ushort[] values, int count)
        {
            _values = values;
            _count = count;
        }

        public override int Cardinality => _count;

        public override bool Contains(ushort value)
        {
            return Array.BinarySearch(_values, 0, _count, value) >= 0;
        }

        public override Container Add(ushort value)
        {
            int idx = Array.BinarySearch(_values, 0, _count, value);
            if (idx >= 0) return this; // already present

            int insertIdx = ~idx;

            if (_count >= ArrayTooBitmapThreshold)
            {
                // Convert to bitmap
                var bc = new BitmapContainer();
                for (int i = 0; i < _count; i++)
                    bc.SetBit(_values[i]);
                bc.SetBit(value);
                return bc;
            }

            if (_count == _values.Length)
                Array.Resize(ref _values, _values.Length * 2);

            if (insertIdx < _count)
                Array.Copy(_values, insertIdx, _values, insertIdx + 1, _count - insertIdx);

            _values[insertIdx] = value;
            _count++;
            return this;
        }

        public override Container Remove(ushort value)
        {
            int idx = Array.BinarySearch(_values, 0, _count, value);
            if (idx < 0) return this;

            _count--;
            if (idx < _count)
                Array.Copy(_values, idx + 1, _values, idx, _count - idx);

            return this;
        }

        public override IEnumerable<ushort> Enumerate()
        {
            for (int i = 0; i < _count; i++)
                yield return _values[i];
        }

        public ReadOnlySpan<ushort> GetSortedValues() => _values.AsSpan(0, _count);

        public static ArrayContainer FromBitmap(BitmapContainer bc)
        {
            var values = new ushort[bc.Cardinality];
            int idx = 0;
            foreach (var v in bc.EnumerateAll())
                values[idx++] = v;
            return new ArrayContainer(values, idx);
        }
    }

    internal sealed class BitmapContainer : Container
    {
        private readonly ulong[] _bits;
        private int _cardinality;

        public BitmapContainer()
        {
            _bits = new ulong[1024]; // 1024 * 64 = 65536 bits
            _cardinality = 0;
        }

        internal BitmapContainer(ulong[] bits, int cardinality)
        {
            _bits = bits;
            _cardinality = cardinality;
        }

        public override int Cardinality => _cardinality;

        public override bool Contains(ushort value)
        {
            return (_bits[value >> 6] & (1UL << (value & 63))) != 0;
        }

        internal void SetBit(ushort value)
        {
            int word = value >> 6;
            ulong mask = 1UL << (value & 63);
            if ((_bits[word] & mask) == 0)
            {
                _bits[word] |= mask;
                _cardinality++;
            }
        }

        internal ulong GetWord(int index) => _bits[index];

        internal void SetWord(int index, ulong value)
        {
            int oldPop = BitOperations.PopCount(_bits[index]);
            _bits[index] = value;
            _cardinality += BitOperations.PopCount(value) - oldPop;
        }

        public override Container Add(ushort value)
        {
            SetBit(value);
            return this;
        }

        public override Container Remove(ushort value)
        {
            int word = value >> 6;
            ulong mask = 1UL << (value & 63);
            if ((_bits[word] & mask) != 0)
            {
                _bits[word] &= ~mask;
                _cardinality--;
                if (_cardinality <= BitmapToArrayThreshold)
                    return ArrayContainer.FromBitmap(this);
            }
            return this;
        }

        public override IEnumerable<ushort> Enumerate() => EnumerateAll();

        internal IEnumerable<ushort> EnumerateAll()
        {
            for (int word = 0; word < 1024; word++)
            {
                ulong bits = _bits[word];
                while (bits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    yield return (ushort)(word * 64 + bit);
                    bits &= bits - 1; // clear lowest set bit
                }
            }
        }
    }

    internal sealed class RunContainer : Container
    {
        // Stored as alternating pairs: start0, length0, start1, length1, ...
        // Each run represents [start, start + length] inclusive
        private readonly ushort[] _runs;
        private readonly int _numRuns;
        private readonly int _cardinality;

        private RunContainer(ushort[] runs, int numRuns, int cardinality)
        {
            _runs = runs;
            _numRuns = numRuns;
            _cardinality = cardinality;
        }

        public override int Cardinality => _cardinality;

        public override bool Contains(ushort value)
        {
            // Binary search on run starts
            int lo = 0, hi = _numRuns - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                ushort start = _runs[mid * 2];
                ushort length = _runs[mid * 2 + 1];
                if (value < start)
                    hi = mid - 1;
                else if (value > start + length)
                    lo = mid + 1;
                else
                    return true;
            }
            return false;
        }

        public override Container Add(ushort value)
        {
            if (Contains(value)) return this;
            return Expand().Add(value);
        }

        public override Container Remove(ushort value)
        {
            if (!Contains(value)) return this;
            return Expand().Remove(value);
        }

        public override IEnumerable<ushort> Enumerate()
        {
            for (int i = 0; i < _numRuns; i++)
            {
                ushort start = _runs[i * 2];
                ushort length = _runs[i * 2 + 1];
                for (int v = start; v <= start + length; v++)
                    yield return (ushort)v;
            }
        }

        /// <summary>The same values as a list, or as bits when there are too many for a list.</summary>
        private Container Expand()
        {
            Container expanded = new ArrayContainer();
            foreach (ushort v in Enumerate())
                expanded = expanded.Add(v);
            return expanded;
        }

        public static RunContainer FromSortedValues(ReadOnlySpan<ushort> sorted)
        {
            if (sorted.Length == 0)
                return new RunContainer(Array.Empty<ushort>(), 0, 0);

            // Count runs first
            int runs = 1;
            for (int i = 1; i < sorted.Length; i++)
            {
                if (sorted[i] != sorted[i - 1] + 1)
                    runs++;
            }

            var runData = new ushort[runs * 2];
            int runIdx = 0;
            ushort start = sorted[0];
            ushort length = 0;

            for (int i = 1; i < sorted.Length; i++)
            {
                if (sorted[i] == sorted[i - 1] + 1)
                {
                    length++;
                }
                else
                {
                    runData[runIdx++] = start;
                    runData[runIdx++] = length;
                    start = sorted[i];
                    length = 0;
                }
            }
            runData[runIdx++] = start;
            runData[runIdx] = length;

            return new RunContainer(runData, runs, sorted.Length);
        }

        internal (ushort Start, ushort Length)[] GetRuns()
        {
            var result = new (ushort Start, ushort Length)[_numRuns];
            for (int i = 0; i < _numRuns; i++)
                result[i] = (_runs[i * 2], _runs[i * 2 + 1]);
            return result;
        }

        internal static RunContainer FromRuns((ushort Start, ushort Length)[] runs)
        {
            var runData = new ushort[runs.Length * 2];
            int cardinality = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                runData[i * 2] = runs[i].Start;
                runData[i * 2 + 1] = runs[i].Length;
                cardinality += runs[i].Length + 1;
            }
            return new RunContainer(runData, runs.Length, cardinality);
        }
    }
}

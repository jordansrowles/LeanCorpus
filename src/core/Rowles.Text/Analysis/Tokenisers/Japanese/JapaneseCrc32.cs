namespace Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

/// <summary>IEEE 802.3 CRC-32 (polynomial <c>0xEDB88320</c>) for lattice-dictionary codec sections.</summary>
internal static class JapaneseCrc32
{
    private static readonly uint[] Table = BuildTable();

    /// <summary>The state to start an incremental checksum from.</summary>
    internal const uint Initial = 0xFFFFFFFFu;

    internal static uint Compute(ReadOnlySpan<byte> data) => Finish(Update(Initial, data));

    internal static uint Update(uint state, ReadOnlySpan<byte> data)
    {
        foreach (byte item in data)
            state = Table[(state ^ item) & 0xFF] ^ (state >> 8);
        return state;
    }

    internal static uint Finish(uint state) => state ^ 0xFFFFFFFFu;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }
}

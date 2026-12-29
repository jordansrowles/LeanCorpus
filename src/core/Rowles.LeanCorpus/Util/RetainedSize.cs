namespace Rowles.LeanCorpus.Util;

/// <summary>Estimates the managed memory held by arrays, for retained-resource accounting.</summary>
internal static class RetainedSize
{
    private const int ObjectOverheadBytes = 24;

    /// <summary>Estimates an array of <paramref name="length"/> elements; an empty array counts as zero.</summary>
    internal static long OfArray(long length, int elementSize)
        => length == 0 ? 0 : ObjectOverheadBytes + length * elementSize;

    /// <summary>Estimates an array of strings together with the strings themselves.</summary>
    internal static long OfStrings(string[] values)
    {
        long bytes = OfArray(values.LongLength, IntPtr.Size);
        foreach (string value in values)
            bytes += OfString(value);
        return bytes;
    }

    /// <summary>Estimates a string.</summary>
    internal static long OfString(string? value)
        => value is null ? 0 : ObjectOverheadBytes + (long)value.Length * sizeof(char);
}

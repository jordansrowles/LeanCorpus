using System.Collections;
using System.Reflection;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Tests.Core.Fixtures;

/// <summary>What an open segment keeps for a vector field.</summary>
internal static class VectorFieldInternals
{
    /// <summary>The lock for the first use of this field.</summary>
    public static object LoadLock(SegmentReaderState state, string field) => Property(state, field, "LoadLock")!;

    /// <summary>The open reader for the vectors of this field, or <see langword="null"/> before the first use.</summary>
    public static VectorReader? Reader(SegmentReaderState state, string field) => (VectorReader?)Property(state, field, "Vector");

    private static object? Property(SegmentReaderState state, string field, string name)
    {
        var fields = (IDictionary)typeof(SegmentReaderState).GetField("_vectorFieldStates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(state)!;
        object of = fields[field]!;
        return of.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(of);
    }
}

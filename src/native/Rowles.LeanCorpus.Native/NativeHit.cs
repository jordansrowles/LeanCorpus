using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

/// <summary>One matching document.</summary>
[NativeStruct("lc_hit")]
internal struct NativeHit
{
    public int DocId;
    public float Score;
}

using Rowles.LeanCorpus.Codecs.Vectors;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Vector file paths for a persisted field. A field uses its recorded <see cref="VectorFieldInfo.FileStem"/>
/// when it has one, and otherwise the original layout from <see cref="VectorFilePaths"/>.
/// </summary>
internal static class VectorFieldFiles
{
    /// <summary>Returns the per-field <c>.vec</c> file path for a persisted field.</summary>
    public static string VectorFile(string basePath, VectorFieldInfo field)
        => VectorFilePaths.ForStem(basePath, StemOf(field), "vec");

    /// <summary>Returns the per-field <c>.vq</c> file path for a persisted field.</summary>
    public static string QuantisedVectorFile(string basePath, VectorFieldInfo field)
        => VectorFilePaths.ForStem(basePath, StemOf(field), "vq");

    /// <summary>Returns the per-field <c>.hnsw</c> file path for a persisted field.</summary>
    public static string HnswFile(string basePath, VectorFieldInfo field)
        => VectorFilePaths.ForStem(basePath, StemOf(field), "hnsw");

    /// <summary>Returns the per-field <c>.vgr</c> file path for a persisted field.</summary>
    public static string GraphFile(string basePath, VectorFieldInfo field)
        => VectorFilePaths.ForStem(basePath, StemOf(field), "vgr");

    /// <summary>Returns the file stem a persisted field uses.</summary>
    public static string StemOf(VectorFieldInfo field) => field.FileStem ?? VectorFilePaths.Sanitise(field.FieldName);
}

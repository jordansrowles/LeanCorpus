using System.Security.Cryptography;
using System.Text;

namespace Rowles.LeanCorpus.Codecs.Vectors;

/// <summary>
/// Helpers for resolving per-field vector and HNSW file paths within a segment.
/// Convention: "<c>{segmentId}_v_{stem}.{ext}</c>" so multiple vector fields can co-exist in one
/// segment without colliding with the legacy single-vector layout. The stem is the sanitised field
/// name, except for fields whose sanitised names differ only by letter case within one segment: those
/// would share a file on a case-insensitive file system, so each gets a stem derived from its exact
/// name, recorded in the segment's vector field metadata.
/// </summary>
internal static class VectorFilePaths
{
    /// <summary>Returns the path of a vector file with the given stem and extension.</summary>
    public static string ForStem(string basePath, string stem, string extension)
        => $"{basePath}_v_{stem}.{extension}";

    /// <summary>
    /// Returns the stem to record for <paramref name="fieldName"/> in a new segment whose vector fields
    /// are <paramref name="segmentFieldNames"/>, or <see langword="null"/> when the sanitised name is
    /// unique ignoring case and the field keeps the original layout.
    /// </summary>
    public static string? DisambiguatedStem(string fieldName, IEnumerable<string> segmentFieldNames)
    {
        string stem = Sanitise(fieldName);
        foreach (string other in segmentFieldNames)
        {
            if (!string.Equals(other, fieldName, StringComparison.Ordinal)
                && string.Equals(Sanitise(other), stem, StringComparison.OrdinalIgnoreCase))
            {
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fieldName));
                return $"{stem}-{Convert.ToHexString(hash, 0, 8)}";
            }
        }

        return null;
    }

    /// <summary>Returns whether <paramref name="stem"/> is a stem this class can produce.</summary>
    public static bool IsValidStem(string stem)
    {
        if (stem.Length is 0 or > 512)
            return false;
        foreach (char c in stem)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
                return false;
        }

        return true;
    }

    /// <summary>Returns the original-layout <c>.vec</c> file path for a field name.</summary>
    public static string VectorFile(string basePath, string fieldName)
        => $"{basePath}_v_{Sanitise(fieldName)}.vec";
    /// <summary>Returns the per-field <c>.vq</c> (quantised vector) file path.</summary>
    public static string QuantisedVectorFile(string basePath, string fieldName)
        => $"{basePath}_v_{Sanitise(fieldName)}.vq";


    /// <summary>Returns the per-field <c>.hnsw</c> file path.</summary>
    public static string HnswFile(string basePath, string fieldName)
        => $"{basePath}_v_{Sanitise(fieldName)}.hnsw";

    /// <summary>Returns the per-field <c>.vgr</c> (Float32 vector graph) file path.</summary>
    public static string GraphFile(string basePath, string fieldName)
        => $"{basePath}_v_{Sanitise(fieldName)}.vgr";

    /// <summary>
    /// Returns a filesystem-safe representation of <paramref name="fieldName"/>.
    /// Unsafe names receive a hash suffix so different names cannot collapse to the same path.
    /// </summary>
    public static string Sanitise(string fieldName)
    {
        ArgumentException.ThrowIfNullOrEmpty(fieldName);
        Span<char> buf = fieldName.Length <= 256 ? stackalloc char[fieldName.Length] : new char[fieldName.Length];
        bool changed = false;
        for (int i = 0; i < fieldName.Length; i++)
        {
            char c = fieldName[i];
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                buf[i] = c;
            }
            else
            {
                buf[i] = '_';
                changed = true;
            }
        }

        string safe = new(buf);
        if (!changed)
            return safe;

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fieldName));
        return $"{safe}_{Convert.ToHexString(hash, 0, 8)}";
    }
}

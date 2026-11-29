using System.Text;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.TermDictionary;

/// <summary>
/// Writes a sorted term dictionary as a real FST (Daciuk minimal acyclic transducer)
/// behind the standard LeanCorpus codec header. The FST blob is self-describing
/// (starts with its own <c>FST1</c> magic and contains the root address and key count).
/// Outputs are the postings file offsets supplied by the caller.
/// </summary>
internal static class TermDictionaryWriter
{
    internal static void Write(string filePath, List<string> sortedTerms, Dictionary<string, long> postingsOffsets,
        bool durable = false, bool dropPageCache = false, CodecCatalog? catalog = null)
    {
        var blob = BuildFst(sortedTerms, postingsOffsets);
        WriteBlob(filePath, blob, durable, dropPageCache, catalog);
    }

    /// <summary>
    /// Writes a pre-built FST blob to a dictionary file.
    /// </summary>
    internal static void WriteBlob(string filePath, byte[] fstBlob, bool durable = false, bool dropPageCache = false, CodecCatalog? catalog = null)
    {
        var descriptor = (catalog ?? CodecCatalog.Default).GetFile("leancorpus.term-dictionary.data");
        CodecFileWriter.WriteAtomically(
            filePath,
            descriptor,
            durable,
            body => body.WriteBytes(fstBlob),
            dropPageCache);
    }

    private static byte[] BuildFst(List<string> sortedTerms, Dictionary<string, long> postingsOffsets)
    {
        // Callers may pass terms in StringComparer.Ordinal (UTF-16) order, but FstBuilder enforces
        // strict UTF-8 byte order, which differs on surrogates. Re-encode and sort here.
        int n = sortedTerms.Count;
        if (n == 0)
            return new FstBuilder().Finish();

        var encoded = new (byte[] KeyUtf8, long Output)[n];
        for (int i = 0; i < n; i++)
        {
            string term = sortedTerms[i];
            encoded[i] = (Encoding.UTF8.GetBytes(term), postingsOffsets[term]);
        }
        Array.Sort(encoded, (a, b) => a.KeyUtf8.AsSpan().SequenceCompareTo(b.KeyUtf8));

        var builder = new FstBuilder();
        builder.EnsureNodeCapacity(n);
        for (int i = 0; i < n; i++)
            builder.Add(encoded[i].KeyUtf8, encoded[i].Output);

        return builder.Finish();
    }

    /// <summary>
    /// Streams pre-sorted (UTF-8 bytes ascending) term/offset pairs into a new dictionary file.
    /// Used by the migrator to upgrade legacy dictionaries without materialising every
    /// term string.
    /// </summary>
    internal static void WriteSorted(string filePath, IEnumerable<(byte[] KeyUtf8, long Output)> sortedPairs, bool durable = false)
    {
        var builder = new FstBuilder();
        foreach (var (key, offset) in sortedPairs)
            builder.Add(key, offset);

        WriteBlob(filePath, builder.Finish(), durable);
    }
}

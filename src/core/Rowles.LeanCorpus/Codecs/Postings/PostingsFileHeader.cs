using System.IO;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Manual header read/write for postings files.
/// v1 used the CodecKit envelope: [version:byte][VarInt64 bodyLen][body].
/// v2 streams directly: [version:byte][body] (ADR008 custom header).
/// v3 uses the CodecKit trailer: [version:byte][body][bodyLen:int64].
/// v4 keeps the trailer and stores each term's metadata after its posting body.
/// v5 keeps that order with variable-length term records, compact skip data and derived position counts (see <see cref="PostingsTermMetadata"/>).
/// </summary>
internal static class PostingsFileHeader
{
    internal const byte V1 = 1;
    internal const byte V2 = 2;
    internal const byte V3 = 3;
    internal const byte V4 = 4;
    internal const byte V5 = 5;

    // The body's version byte is not at file offset 0 for canonical CodecKit frames, so term readers
    // resolve the real version once per input and reuse it.
    private static readonly ConditionalWeakTable<IndexInput, StrongBox<byte>> s_versions = new();

    /// <summary>Records the version validated for <paramref name="input"/>.</summary>
    internal static void RememberVersion(IndexInput input, byte version)
        => s_versions.AddOrUpdate(input, new StrongBox<byte>(version));

    /// <summary>
    /// Gets the postings version of <paramref name="input"/>, reading the header once when it was not
    /// validated on open. The read restores the input's shared position.
    /// </summary>
    internal static byte GetVersion(IndexInput input)
    {
        if (s_versions.TryGetValue(input, out var known))
            return known.Value;

        lock (input)
        {
            if (s_versions.TryGetValue(input, out known))
                return known.Value;
            long saved = input.Position;
            try
            {
                input.Seek(0);
                byte version = ReadVersion(input);
                RememberVersion(input, version);
                return version;
            }
            finally
            {
                input.Seek(saved);
            }
        }
    }

    /// <summary>
    /// Reads the version byte and skips any v1-only VarInt64 length prefix.
    /// Returns the raw version byte; callers must validate against the current version.
    /// </summary>
    internal static byte ReadVersion(BinaryReader reader)
    {
        byte version = reader.ReadByte();

        if (version == V1)
            SkipVarInt64(reader);

        return version;
    }

    /// <summary>
    /// <see cref="IndexInput"/> overload of <see cref="ReadVersion(BinaryReader)"/>.
    /// </summary>
    internal static byte ReadVersion(IndexInput input)
    {
        long start = input.Position;
        if (input.Length - start >= sizeof(int))
        {
            int magic = input.ReadInt32();
            input.Seek(start);
            if (unchecked((uint)magic) == CodecFileWriter.Magic)
            {
                var descriptor = CodecCatalog.Default.GetFile("leancorpus.postings.data");
                using var session = CodecFileReader.Open(input, descriptor);
                input.Seek(session.Metadata.BodyStart);
                return checked((byte)session.Metadata.FormatVersion);
            }
        }

        byte version = input.ReadByte();

        if (version == V1)
            SkipVarInt64(input);

        return version;
    }

    private static void SkipVarInt64(BinaryReader reader)
    {
        for (int i = 0; i < 10; i++)
        {
            byte b = reader.ReadByte();
            if ((b & 0x80) == 0) return;
        }

        throw new InvalidDataException("VarInt64 body length is malformed (exceeds 10 bytes).");
    }

    private static void SkipVarInt64(IndexInput input)
    {
        for (int i = 0; i < 10; i++)
        {
            byte b = input.ReadByte();
            if ((b & 0x80) == 0) return;
        }

        throw new InvalidDataException("VarInt64 body length is malformed (exceeds 10 bytes).");
    }
}

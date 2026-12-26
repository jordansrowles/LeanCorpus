using System.Buffers;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.StoredFields;

/// <summary>
/// Streaming variant of <see cref="StoredFieldsWriter"/> for the merge path.
/// Documents are added one at a time and flushed in byte-bounded blocks so that
/// at most one raw block sits in RAM rather than the whole merged segment.
/// </summary>
internal sealed class StoredFieldsStreamWriter : IDisposable
{
    private const int DefaultBlockSize = 16;

    /// <summary>One block in this many may be cut short so that the blocks after it can be copied whole.</summary>
    private const int BlocksPerShortBlock = 32;

    private readonly IndexOutput _fdtOutput;
    private readonly CodecWriteSession _fdtScope;
    private readonly string _fdtPath;
    private readonly string _fdxPath;
    private readonly int _blockSize;
    private readonly FieldCompressionPolicy _compression;
    private readonly IFieldCompressionCodec _compressionCodec;
    private readonly ArrayBufferWriter<byte> _rawBuf;
    private readonly List<long> _blockOffsets;
    private readonly List<int> _intraOffsets;
    private readonly Dictionary<string, int> _fieldNameToId = new(StringComparer.Ordinal);
    private readonly List<string> _fieldNames = [];
    private readonly Dictionary<StoredFieldsReader, int[]?> _fieldIdsBySource = [];
    private StoredFieldsReader? _source;
    // The number here of each of the source's fields. Null when they are the same.
    private int[]? _sourceFieldIds;
    private int _shortBlocks;

    private int _docsInBlock;
    private int _docCount;
    private bool _failed;
    private bool _disposed;

    internal StoredFieldsStreamWriter(string fdtPath, string fdxPath,
        int blockSize = DefaultBlockSize,
        FieldCompressionPolicy compression = FieldCompressionPolicy.Deflate,
        CodecCatalog? catalog = null)
    {
        CompressionCodecRegistry.MarkIndexOpened();
        _compressionCodec = (catalog ?? CodecCatalog.Default).GetCompressionCodec((byte)compression);
        StoredFieldsBlockPolicy.ValidateMaximumDocumentCount(blockSize);
        _fdtPath = fdtPath;
        _fdxPath = fdxPath;
        _blockSize = blockSize;
        _compression = compression;
        _rawBuf = new ArrayBufferWriter<byte>(4096);
        _blockOffsets = new List<long>();
        _intraOffsets = new List<int>(blockSize);

        _fdtOutput = new IndexOutput(fdtPath);
        _fdtScope = CodecFileWriter.Begin(_fdtOutput, StoredFieldsCodecFiles.Data);
        _fdtScope.Output.WriteInt32(blockSize);
        _fdtScope.Output.WriteByte((byte)compression);
    }

    internal void AddDocument(IReadOnlyDictionary<string, IReadOnlyList<StoredFieldValue>> fields)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            long documentRawLength = StoredFieldsBlockEncoder.GetDictionaryDocumentRawLength(
                fields, _fieldNameToId, _fieldNames);
            StoredFieldsBlockPolicy.ValidateRawLength(documentRawLength);
            Span<byte> encodeBuf = stackalloc byte[512];

            if (documentRawLength > StoredFieldsBlockPolicy.TargetRawBytes)
            {
                FlushBlock();
                var oversizedBuffer = new ArrayBufferWriter<byte>(checked((int)documentRawLength));
                StoredFieldsBlockEncoder.WriteDictionaryDocument(
                    oversizedBuffer, fields, _fieldNameToId, _fieldNames, encodeBuf);
                StoredFieldsWriter.WriteBlock(
                    _fdtScope.Output, _blockOffsets, oversizedBuffer.WrittenSpan, [0], _compressionCodec);
            }
            else
            {
                if (StoredFieldsBlockPolicy.ShouldFlushBeforeAdd(
                        _docsInBlock, _rawBuf.WrittenCount, documentRawLength, _blockSize))
                    FlushBlock();

                _intraOffsets.Add(_rawBuf.WrittenCount);
                StoredFieldsBlockEncoder.WriteDictionaryDocument(
                    _rawBuf, fields, _fieldNameToId, _fieldNames, encodeBuf);
                _docsInBlock++;
                if (StoredFieldsBlockPolicy.ShouldFlushAfterAdd(_docsInBlock, _rawBuf.WrittenCount, _blockSize))
                    FlushBlock();
            }

            _docCount++;
        }
        catch
        {
            _failed = true;
            throw;
        }
    }

    /// <summary>
    /// Copies documents of another file: a whole compressed block when the documents after this one are its next ones and
    /// it is stored as this file would store it, and otherwise one document.
    /// </summary>
    /// <param name="source">A file whose documents have the current encoding. Its checksum has been checked.</param>
    /// <param name="docId">The first document to copy.</param>
    /// <param name="available">How many documents, from this one on, follow each other in both files.</param>
    /// <returns>The number of documents copied.</returns>
    internal int CopyDocuments(StoredFieldsReader source, int docId, int available)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            UseSource(source);
            if (TryCopyBlock(source, docId, available, out int copied))
                return copied;

            AddEncodedDocument(source.ReadEncodedDocument(docId).Span, source.FieldNames);
            return 1;
        }
        catch
        {
            _failed = true;
            throw;
        }
    }

    private void UseSource(StoredFieldsReader source)
    {
        if (ReferenceEquals(source, _source))
            return;

        if (!_fieldIdsBySource.TryGetValue(source, out _sourceFieldIds))
        {
            // Blocks can be copied only while the fields have the same numbers. So a source's fields are taken over in its
            // order, unless an earlier source has already given one of the numbers to another field.
            var names = source.FieldNames;
            int shared = Math.Min(names.Length, _fieldNames.Count);
            if (names[..shared].SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_fieldNames)[..shared]))
            {
                foreach (string name in names[shared..])
                    _ = StoredFieldsBlockEncoder.GetOrAddFieldId(name, _fieldNameToId, _fieldNames);
            }
            else
            {
                _sourceFieldIds = new int[names.Length];
                _sourceFieldIds.AsSpan().Fill(-1);
            }

            _fieldIdsBySource.Add(source, _sourceFieldIds);
        }

        _source = source;
    }

    private bool TryCopyBlock(StoredFieldsReader source, int docId, int available, out int copied)
    {
        copied = 0;
        if (_sourceFieldIds is not null || source.Compression != _compression ||
            !source.TryFindBlockStartingAt(docId, out int blockIndex, out int documentCount) ||
            documentCount > available || documentCount > _blockSize ||
            !StoredFieldsBlockPolicy.IsWellFilled(documentCount, source.GetBlockRawLength(blockIndex), _blockSize))
            return false;

        // The documents that wait here have to be written first, as a block that may be short. Short blocks compress badly
        // and are never joined again if every merge adds more, so only a few are allowed.
        if (_docsInBlock > 0 && !StoredFieldsBlockPolicy.IsWellFilled(_docsInBlock, _rawBuf.WrittenCount, _blockSize))
        {
            if ((long)_shortBlocks * BlocksPerShortBlock > _blockOffsets.Count)
                return false;
            _shortBlocks++;
        }

        FlushBlock();
        _blockOffsets.Add(_fdtScope.Output.Position);
        source.CopyBlock(blockIndex, _fdtScope.Output);
        _docCount += documentCount;
        copied = documentCount;
        return true;
    }

    private void AddEncodedDocument(ReadOnlySpan<byte> document, ReadOnlySpan<string> sourceNames)
    {
        StoredFieldsBlockPolicy.ValidateRawLength(document.Length);
        if (document.Length > StoredFieldsBlockPolicy.TargetRawBytes)
        {
            FlushBlock();
            byte[] oversized = document.ToArray();
            ReplaceFieldIds(oversized, sourceNames);
            StoredFieldsWriter.WriteBlock(_fdtScope.Output, _blockOffsets, oversized, [0], _compressionCodec);
            _docCount++;
            return;
        }

        if (StoredFieldsBlockPolicy.ShouldFlushBeforeAdd(_docsInBlock, _rawBuf.WrittenCount, document.Length, _blockSize))
            FlushBlock();

        _intraOffsets.Add(_rawBuf.WrittenCount);
        Span<byte> copy = _rawBuf.GetSpan(document.Length)[..document.Length];
        document.CopyTo(copy);
        ReplaceFieldIds(copy, sourceNames);
        _rawBuf.Advance(document.Length);
        _docsInBlock++;
        _docCount++;
        if (StoredFieldsBlockPolicy.ShouldFlushAfterAdd(_docsInBlock, _rawBuf.WrittenCount, _blockSize))
            FlushBlock();
    }

    private void ReplaceFieldIds(Span<byte> document, ReadOnlySpan<string> sourceNames)
    {
        if (_sourceFieldIds is not null)
            StoredFieldsBlockEncoder.ReplaceFieldIds(document, _sourceFieldIds, sourceNames, _fieldNameToId, _fieldNames);
    }

    private void FlushBlock()
    {
        if (_docsInBlock == 0) return;

        StoredFieldsWriter.WriteBlock(
            _fdtScope.Output, _blockOffsets, _rawBuf.WrittenSpan, _intraOffsets, _compressionCodec);

        _rawBuf.Clear();
        _intraOffsets.Clear();
        _docsInBlock = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (!_failed)
            {
                FlushBlock();
                _fdtScope.Complete();
            }
        }
        catch
        {
            _failed = true;
            throw;
        }
        finally
        {
            try
            {
                _fdtScope.Dispose();
            }
            finally
            {
                _fdtOutput.Dispose();
                if (_failed)
                {
                    TryDeleteFile(_fdtPath);
                    TryDeleteFile(_fdxPath);
                }
            }
        }

        if (_failed)
        {
            TryDeleteFile(_fdtPath);
            TryDeleteFile(_fdxPath);
            return;
        }

        try
        {
            using var fdxOutput = new IndexOutput(_fdxPath);
            using var fdxScope = CodecFileWriter.Begin(fdxOutput, StoredFieldsCodecFiles.Index);
            StoredFieldsBlockEncoder.WriteIndexBody(
                fdxScope.Output, _blockSize, _docCount, _fieldNames, _blockOffsets);
            fdxScope.Complete();
        }
        catch
        {
            TryDeleteFile(_fdtPath);
            TryDeleteFile(_fdxPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { FileOpenRetry.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

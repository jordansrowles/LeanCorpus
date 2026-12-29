using System;
using System.Buffers;
using System.Collections.Generic;
using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
namespace Rowles.LeanCorpus.Codecs.CodecKit.Internal;

/// <summary>
/// Decodes/encodes a fixed number of elements.
/// </summary>
internal sealed class RepeatCodec<T> : ICodec<IReadOnlyList<T>>
{
    private readonly ICodec<T> _elementCodec;
    private readonly int _count;

    public RepeatCodec(ICodec<T> elementCodec, int count)
    {
        _elementCodec = elementCodec ?? throw new ArgumentNullException(nameof(elementCodec));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), "Count must be non-negative.");
        _count = count;
    }

    public IReadOnlyList<T> Decode(ref SequenceReader<byte> reader, CodecContext context)
    {
        var checkpoint = context.Checkpoint(ref reader);
        try
        {
            ThrowIfTooMany(_count, context.GetByteOffset(ref reader), context);

            using var depthGuard = context.PushDepth();
            var items = new T[_count];
            for (int i = 0; i < items.Length; i++)
            {
                using var pathGuard = context.PushPath($"[{i}]");
                items[i] = DecodeElement(_elementCodec, ref reader, context, isLast: i == items.Length - 1);
            }

            return items;
        }
        catch
        {
            context.Rewind(ref reader, checkpoint);
            throw;
        }
    }

    public void Encode(IReadOnlyList<T> value, IBufferWriter<byte> writer, CodecContext context)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));
        if (value.Count != _count)
            throw new CodecValidationException(0, context.CurrentPath,
                $"Expected {_count} elements but got {value.Count}");
        ThrowIfTooMany(_count, 0, context);

        for (int i = 0; i < value.Count; i++)
        {
            using var depthGuard = context.PushDepth();
            _elementCodec.Encode(value[i], writer, context);
        }
    }

    internal static T DecodeElement(ICodec<T> codec, ref SequenceReader<byte> reader, CodecContext context, bool isLast)
    {
        if (isLast)
            return codec.Decode(ref reader, context);
        using (context.FollowedByMore())
            return codec.Decode(ref reader, context);
    }

    internal static void ThrowIfTooMany(long count, long offset, CodecContext context)
    {
        if (count > context.Options.MaxSequenceElements)
            throw new LimitExceededException(
                CodecErrorCode.SequenceTooLarge, offset, context.CurrentPath,
                "SequenceElements", count, context.Options.MaxSequenceElements);
    }
}

/// <summary>
/// Decodes/encodes a count-prefixed list: [count][elements...].
/// </summary>
internal sealed class RepeatPrefixedCodec<T> : ICodec<IReadOnlyList<T>>
{
    private readonly ICodec<T> _elementCodec;
    private readonly ICodec<long> _countCodec;

    public RepeatPrefixedCodec(ICodec<T> elementCodec, ICodec<long> countCodec)
    {
        _elementCodec = elementCodec ?? throw new ArgumentNullException(nameof(elementCodec));
        _countCodec = countCodec ?? throw new ArgumentNullException(nameof(countCodec));
    }

    public IReadOnlyList<T> Decode(ref SequenceReader<byte> reader, CodecContext context)
    {
        var checkpoint = context.Checkpoint(ref reader);
        try
        {
            long count;
            using (context.FollowedByMore())
                count = _countCodec.Decode(ref reader, context);

            if (count < 0)
                throw new CodecValidationException(
                    CodecErrorCode.InvalidValue,
                    context.GetByteOffset(ref reader),
                    context.CurrentPath,
                    $"Negative element count: {count}");

            RepeatCodec<T>.ThrowIfTooMany(count, context.GetByteOffset(ref reader), context);

            var items = new T[(int)count];
            for (int i = 0; i < items.Length; i++)
            {
                using var depthGuard = context.PushDepth();
                items[i] = RepeatCodec<T>.DecodeElement(_elementCodec, ref reader, context, isLast: i == items.Length - 1);
            }

            return items;
        }
        catch
        {
            context.Rewind(ref reader, checkpoint);
            throw;
        }
    }

    public void Encode(IReadOnlyList<T> value, IBufferWriter<byte> writer, CodecContext context)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));

        RepeatCodec<T>.ThrowIfTooMany(value.Count, 0, context);
        _countCodec.Encode(value.Count, writer, context);

        for (int i = 0; i < value.Count; i++)
        {
            using var depthGuard = context.PushDepth();
            _elementCodec.Encode(value[i], writer, context);
        }
    }
}

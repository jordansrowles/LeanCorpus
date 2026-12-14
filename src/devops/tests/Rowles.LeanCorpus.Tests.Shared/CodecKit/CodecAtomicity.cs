using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;

namespace Rowles.LeanCorpus.Tests.Shared.CodecKit;

internal static class CodecAtomicity
{
    // Checks the reader independently of the exception: a structured failure must leave the
    // sequence, position and consumed count exactly as they were before the call.
    internal static CodecResult Decode<T>(ICodec<T> codec, ReadOnlySequence<byte> sequence, string name, CodecContext context, int prefixLength)
    {
        var reader = new SequenceReader<byte>(sequence);
        reader.Advance(prefixLength);
        var start = reader.Position;
        byte[] unread = reader.UnreadSequence.ToArray();
        try
        {
            codec.Decode(ref reader, context);
            return new(CodecOutcome.Decoded, reader.Consumed, null);
        }
        catch (Exception error)
        {
            var outcome = CodecOutcome.Classify(error);
            if (!outcome.IsStructured)
                return new(outcome, reader.Consumed, $"{name} threw {outcome}: {error.Message.ReplaceLineEndings(" ")}");
            bool atomic = reader.Consumed == prefixLength && reader.Sequence.Start.Equals(sequence.Start) &&
                reader.Sequence.End.Equals(sequence.End) && reader.Position.Equals(start) &&
                reader.UnreadSequence.ToArray().AsSpan().SequenceEqual(unread);
            return new(outcome, reader.Consumed, atomic ? null : $"{name} moved the reader on {outcome}: consumed {reader.Consumed}");
        }
    }
}

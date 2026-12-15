using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;
using Rowles.LeanCorpus.Tests.Shared.CodecKit;

namespace Rowles.LeanCorpus.Tests.BrowserApp;

public static partial class BrowserCases
{
    private static string CodecChaos()
    {
        var context = new CodecContext(CodecOptions.Default, CodecRegistry.Default);
        byte[] encoded = [99, 1, 2, 3, 4, 5, 6, 7, 8];
        var valid = CodecAtomicity.Decode(Codec.Int64LE, new ReadOnlySequence<byte>(encoded), "Int64LE", context, 1);
        Check(valid.Outcome == CodecOutcome.Decoded && valid.Consumed == encoded.Length, "Valid integer rejected.");
        for (int length = 1; length < encoded.Length; length++)
        {
            var mutation = new ByteMutation(MutationKind.Truncate, length, 0, []);
            var bytes = mutation.Apply(encoded, encoded.Length);
            var result = CodecAtomicity.Decode(Codec.Int64LE, new ReadOnlySequence<byte>(bytes), "Int64LE", context, 1);
            Check(result.Outcome.IsStructured && result.Failure is null && result.Consumed == 1,
                $"Truncation at {length}: {result}");
        }
        return "All truncated integers rejected atomically";
    }

    private static string MappingFault()
    {
        string root = Path.Combine("/leancorpus-tests", Guid.NewGuid().ToString("N"));
        using var directory = new MMapDirectory(root);
        const string file = "fault.cfs";
        File.WriteAllBytes(Path.Combine(root, file), [42]);
        IndexInput.MappingFaultForTesting.Value = static _ => new IOException("Simulated mapping exhaustion");
        try
        {
            Expect<IndexInputMappingException>(() => directory.OpenInput(file).Dispose());
        }
        finally
        {
            IndexInput.MappingFaultForTesting.Value = null;
        }

        using var reopened = directory.OpenInput(file);
        Check(reopened.ReadByte() == 42, "Failed mapping poisoned the next open.");
        return "Mapping failure distinguished from corruption";
    }
}

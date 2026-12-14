using System.Security.Cryptography;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

/// <summary>Identifies the exact bytes a mutation plan was generated against.</summary>
internal sealed record ChaosInputIdentity(int Length, string Sha256)
{
    internal static ChaosInputIdentity Of(ReadOnlySpan<byte> input) =>
        new(input.Length, Convert.ToHexString(SHA256.HashData(input)));
}

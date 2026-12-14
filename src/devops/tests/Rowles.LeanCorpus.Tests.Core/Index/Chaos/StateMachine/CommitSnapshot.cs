using System.Collections.Immutable;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed record CommitSnapshot(
    int Generation,
    long ContentToken,
    ImmutableDictionary<string, ModelDocument> Documents)
{
    public bool Contains(string id) => Documents.ContainsKey(id);
}

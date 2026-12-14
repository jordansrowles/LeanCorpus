using System.Collections.Immutable;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed record TwoPhaseCommitModel(
    ImmutableDictionary<string, ModelDocument> Working,
    ImmutableDictionary<string, ModelDocument> Committed,
    ImmutableDictionary<string, ModelDocument>? Prepared,
    int NextId)
{
    public static TwoPhaseCommitModel Empty { get; } = new(EmptyDocuments(), EmptyDocuments(), null, 0);

    public bool HasPreparedCommit => Prepared is not null;

    public TwoPhaseCommitModel Add(ModelDocument document) => this with
    {
        Working = Working.SetItem(document.Id, document),
        NextId = NextId + 1
    };

    public TwoPhaseCommitModel Delete(string id) => this with { Working = Working.Remove(id) };

    public TwoPhaseCommitModel Prepare() => this with { Prepared = Working };

    public TwoPhaseCommitModel Commit() => this with { Committed = Working, Prepared = null };

    public TwoPhaseCommitModel Rollback() => this with { Working = Committed, Prepared = null };

    public TwoPhaseCommitModel Restart() => Prepared is null
        ? this with { Working = Committed }
        : this with { Working = Prepared, Committed = Prepared, Prepared = null };

    private static ImmutableDictionary<string, ModelDocument> EmptyDocuments() =>
        ImmutableDictionary.Create<string, ModelDocument>(StringComparer.Ordinal);
}

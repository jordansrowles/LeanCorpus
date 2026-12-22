using System.Collections.Immutable;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.TwoPhase;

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

    // Closing the writer abandons a prepared commit, so a restart returns to the last commit.
    public TwoPhaseCommitModel Restart() => this with { Working = Committed, Prepared = null };

    private static ImmutableDictionary<string, ModelDocument> EmptyDocuments() =>
        ImmutableDictionary.Create<string, ModelDocument>(StringComparer.Ordinal);
}

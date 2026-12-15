using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.TwoPhase;

internal sealed class TwoPhaseDeleteOperation(string id) : TwoPhaseCommitOperation
{
    public override bool Pre(TwoPhaseCommitModel model) => !model.HasPreparedCommit && model.Working.ContainsKey(id);
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Delete(id);
    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model) { actual.Delete(id); return Succeeds(); }
    public override string ToString() => $"Delete({id})";
}

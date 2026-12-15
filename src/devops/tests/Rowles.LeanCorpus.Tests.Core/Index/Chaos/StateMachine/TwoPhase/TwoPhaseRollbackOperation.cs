using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.TwoPhase;

internal sealed class TwoPhaseRollbackOperation : TwoPhaseCommitOperation
{
    public override bool Pre(TwoPhaseCommitModel model) => model.HasPreparedCommit;
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Rollback();
    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model) { actual.Rollback(); actual.AssertPrepared(false); actual.AssertCommitted(model.Committed); return Succeeds(); }
    public override string ToString() => "Rollback()";
}

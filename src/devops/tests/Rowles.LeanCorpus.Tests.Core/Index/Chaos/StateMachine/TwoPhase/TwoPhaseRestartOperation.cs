using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.TwoPhase;

internal sealed class TwoPhaseRestartOperation : TwoPhaseCommitOperation
{
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Restart();
    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model) { actual.Restart(); actual.AssertPrepared(false); actual.AssertCommitted(model.Committed); return Succeeds(); }
    public override string ToString() => "Restart()";
}

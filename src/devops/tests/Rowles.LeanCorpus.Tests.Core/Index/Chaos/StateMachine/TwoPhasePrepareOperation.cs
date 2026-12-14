using FsCheck;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class TwoPhasePrepareOperation : TwoPhaseCommitOperation
{
    public override bool Pre(TwoPhaseCommitModel model) => !model.HasPreparedCommit;
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Prepare();
    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model)
    {
        actual.Prepare();
        actual.AssertPrepared(true);
        return Succeeds();
    }
    public override string ToString() => "PrepareCommit()";
}

using FsCheck;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class FailedPublicationOperation : TwoPhaseCommitOperation
{
    public override bool Pre(TwoPhaseCommitModel model) => model.HasPreparedCommit;
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Rollback();

    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model)
    {
        actual.FailPublication();
        actual.AssertPrepared(false);
        actual.AssertCommitted(model.Committed);
        return Succeeds();
    }

    public override string ToString() => "ArmIOFault(Move), Commit(), ClearIOFaults(), Rollback()";
}

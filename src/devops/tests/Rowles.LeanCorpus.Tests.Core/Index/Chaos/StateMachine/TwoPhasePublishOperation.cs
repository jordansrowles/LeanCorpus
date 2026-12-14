using FsCheck;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class TwoPhasePublishOperation : TwoPhaseCommitOperation
{
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Commit();
    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model) { actual.Commit(); actual.AssertPrepared(false); actual.AssertCommitted(model.Committed); return Succeeds(); }
    public override string ToString() => "Commit()";
}

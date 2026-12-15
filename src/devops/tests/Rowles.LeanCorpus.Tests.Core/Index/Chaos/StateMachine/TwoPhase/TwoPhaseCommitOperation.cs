using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.TwoPhase;

internal abstract class TwoPhaseCommitOperation : Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>
{
    protected static Property Succeeds() => Prop.ToProperty(true);
}

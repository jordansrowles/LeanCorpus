using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal abstract class TwoPhaseCommitOperation : Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>
{
    protected static Property Succeeds() => Prop.ToProperty(true);
}

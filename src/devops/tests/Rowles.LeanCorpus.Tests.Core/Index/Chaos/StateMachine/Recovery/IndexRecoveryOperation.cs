using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal abstract class IndexRecoveryOperation : Operation<IndexRecoveryHarness, IndexRecoveryModel>
{
    protected static Property Succeeds() => Prop.ToProperty(true);
}

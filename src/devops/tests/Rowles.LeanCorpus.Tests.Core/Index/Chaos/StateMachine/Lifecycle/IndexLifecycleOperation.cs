using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal abstract class IndexLifecycleOperation : Operation<IndexHarness, IndexModel>
{
    protected static Property Succeeds() => Prop.ToProperty(true);
}

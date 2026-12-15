using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal abstract class IndexReaderLifecycleOperation : Operation<IndexReaderLifecycleHarness, IndexReaderLifecycleModel>
{
    protected static Property Succeeds() => Prop.ToProperty(true);
}

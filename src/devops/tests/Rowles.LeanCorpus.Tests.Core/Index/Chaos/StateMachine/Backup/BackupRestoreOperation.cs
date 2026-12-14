using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal abstract class BackupRestoreOperation : Operation<BackupRestoreHarness, BackupRestoreModel>
{
    protected static Property Succeeds() => Prop.ToProperty(true);
}

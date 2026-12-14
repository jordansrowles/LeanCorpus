using System.Collections.Immutable;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed record BackupArtifactModel(
    int Id,
    ImmutableList<int> ChainIds,
    CommitSnapshot Snapshot,
    bool Healthy,
    bool RequiresParent = false)
{
    public bool IsIncremental => ChainIds.Count > 1;

    public bool CanCorrupt => Snapshot.Documents.Count > 0;
}

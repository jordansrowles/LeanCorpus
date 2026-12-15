namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

/// <summary>Reconciliation applied after the process that owned the files has stopped.</summary>
public enum PowerLossMode
{
    /// <summary>
    /// Unsynced file data is lost, so every surviving tracked file holds its last synced bytes, or
    /// none. Namespace operations are kept as they are.
    /// </summary>
    Normal,

    /// <summary>
    /// As <see cref="Normal"/>, and the namespace also reverts to the last directory barrier:
    /// unpublished names disappear and unpublished deletes and renames are undone.
    /// </summary>
    Aggressive
}

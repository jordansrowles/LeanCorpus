using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>
/// The server's record of a backup, stored beside the engine backup it describes. It carries the index registration so
/// that a restore recreates the schema, topology and settings the data was written with.
/// </summary>
/// <param name="FormatVersion">The descriptor format.</param>
/// <param name="Name">The backup name, which is also its folder name.</param>
/// <param name="Registration">The backed-up index's registration.</param>
/// <param name="ParentBackupName">The backup this one builds on, for an incremental backup.</param>
/// <param name="CommitGeneration">The commit the backup holds.</param>
/// <param name="CreatedUtc">When the backup was taken.</param>
/// <param name="FileCount">The files the commit needs, including inherited ones.</param>
internal sealed record ServerBackupDescriptor(
    int FormatVersion,
    string Name,
    IndexRegistration Registration,
    string? ParentBackupName,
    long CommitGeneration,
    DateTimeOffset CreatedUtc,
    int FileCount)
{
    internal const int CurrentFormatVersion = 1;
}

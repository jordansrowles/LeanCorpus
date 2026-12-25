namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>The result of a codec migration or its dry run.</summary>
/// <param name="DryRun">Whether only a plan was made.</param>
/// <param name="CanExecute">Whether every planned action can run.</param>
/// <param name="Actions">The planned or executed actions, described.</param>
/// <param name="Issues">Format issues found before or after the migration.</param>
public sealed record CodecMigrationResult(bool DryRun, bool CanExecute, IReadOnlyList<string> Actions, IReadOnlyList<string> Issues);

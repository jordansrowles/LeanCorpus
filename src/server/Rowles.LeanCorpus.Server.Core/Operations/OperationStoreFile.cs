using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>The persisted operation registry.</summary>
internal sealed record OperationStoreFile(int FormatVersion, IReadOnlyList<OperationStatus> Operations);

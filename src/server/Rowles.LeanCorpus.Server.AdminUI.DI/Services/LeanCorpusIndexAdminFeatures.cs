using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

/// <summary>
/// The operations the adapter refuses: code-registered indexes are created, deleted, configured and written by the
/// application that registers them.
/// </summary>
internal sealed class LeanCorpusIndexAdminFeatures : IServiceFeatures
{
    /// <inheritdoc />
    public bool Supports(OperationKind operation) => operation is not (
        OperationKind.CreateIndex or
        OperationKind.DeleteIndex or
        OperationKind.UpdateIndexSettings or
        OperationKind.UpdateIndexSchema or
        OperationKind.WriteDocuments);
}

using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Aliases

    /// <inheritdoc />
    public async ValueTask<ServiceResult<AliasesResponse>> ListAliasesAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ListIndexes, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<AliasesResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<AliasesResponse>(start.Context, failure);
        return Success(start.Context, CurrentAliases());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<AliasesResponse>> UpdateAliasesAsync(UpdateAliasesRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.UpdateIndexSettings, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<AliasesResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<AliasesResponse>(start.Context, failure);
        if (await RequireLocalFeatureAsync(cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<AliasesResponse>(start.Context, featureFailure);
        if (request.Actions is null || request.Actions.Count == 0 || request.Actions.Any(action => action is null || !Enum.IsDefined(action.Kind)))
            return Failure<AliasesResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidAliasRequest, "Send at least one add or remove action."));

        if (await ApplyAliasActionsAsync(request.Actions, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            await PublishAuditAsync(start.Context, false, refused.Code, cancellationToken).ConfigureAwait(false);
            return Failure<AliasesResponse>(start.Context, refused);
        }
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, CurrentAliases());
    }

    private async ValueTask<ApiFailure?> ApplyAliasActionsAsync(IReadOnlyList<AliasAction> actions, CancellationToken cancellationToken)
    {
        (string Code, string Message)? refused = await _registry.UpdateAliasesAsync(
            actions.Select(action => (action.Kind == AliasActionKind.Add, action.Alias ?? string.Empty, action.IndexName ?? string.Empty)).ToArray(),
            cancellationToken).ConfigureAwait(false);
        return refused is { } failure ? new ApiFailure(failure.Code, failure.Message) : null;
    }

    /// <summary>Points <paramref name="alias"/> at <paramref name="indexName"/>, removing it from its current index in the same atomic update.</summary>
    private ValueTask<ApiFailure?> SwapAliasAsync(string alias, string indexName, CancellationToken cancellationToken)
    {
        List<AliasAction> actions = [];
        if (_registry.ListAliases().FirstOrDefault(pair => pair.Alias == alias) is { IndexName: { } current } && current != indexName)
            actions.Add(new AliasAction(AliasActionKind.Remove, alias, current));
        actions.Add(new AliasAction(AliasActionKind.Add, alias, indexName));
        return ApplyAliasActionsAsync(actions, cancellationToken);
    }

    private AliasesResponse CurrentAliases() =>
        new(_registry.ListAliases().Select(pair => new IndexAlias(pair.Alias, pair.IndexName)).ToArray());

    /// <summary>Index administration takes an index's own name; an alias would make the target ambiguous after a swap.</summary>
    private ApiFailure? AliasRefusal(string name) => _registry.IsAlias(name)
        ? new ApiFailure(ApiFailureCodes.InvalidIndexName, $"'{name}' is an alias. Administer the index by its own name.")
        : null;

    #endregion
}

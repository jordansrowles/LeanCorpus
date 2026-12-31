using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;

/// <summary>
/// Builds workbench actions over service calls. Requests are parsed and responses written with the contracts'
/// source-generated serialiser, and every call runs through <see cref="LeanCorpusAdminAccess"/> as the signed-in user.
/// </summary>
public sealed class WorkbenchActions(LeanCorpusAdminAccess access)
{
    /// <summary>An action that takes a JSON request. The template is written from <paramref name="sample"/>.</summary>
    public WorkbenchAction Create<TRequest, TResponse>(
        string key,
        string title,
        string description,
        AdminPermission permission,
        TRequest sample,
        JsonTypeInfo<TRequest> request,
        JsonTypeInfo<TResponse> response,
        Func<TRequest, CancellationToken, ValueTask<ServiceResult<TResponse>>> call,
        bool changesData = false,
        OperationKind? operation = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(call);
        string template = Template(JsonSerializer.SerializeToElement(sample, request));
        return new WorkbenchAction(key, title, description, permission, template, changesData, operation, async (json, cancellationToken) =>
        {
            if (!AdminResults.TryParse(json, request, "request", out TRequest? parsed, out ApiFailure? invalid))
                return new WorkbenchOutcome(invalid, null, null);
            ServiceResult<TResponse> result = await access.RunAsync(permission, token => call(parsed!, token), cancellationToken).ConfigureAwait(false);
            return Outcome(result, response);
        });
    }

    /// <summary>An action that takes no request.</summary>
    public WorkbenchAction Create<TResponse>(
        string key,
        string title,
        string description,
        AdminPermission permission,
        JsonTypeInfo<TResponse> response,
        Func<CancellationToken, ValueTask<ServiceResult<TResponse>>> call,
        bool changesData = false,
        OperationKind? operation = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        return new WorkbenchAction(key, title, description, permission, null, changesData, operation, async (_, cancellationToken) =>
        {
            ServiceResult<TResponse> result = await access.RunAsync(permission, call, cancellationToken).ConfigureAwait(false);
            return Outcome(result, response);
        });
    }

    private static WorkbenchOutcome Outcome<TResponse>(ServiceResult<TResponse> result, JsonTypeInfo<TResponse> response) =>
        result.Failure is not null || result.Value is null
            ? new WorkbenchOutcome(result.Failure ?? new ApiFailure(ApiFailureCodes.EmptyResponse, "The server returned no result."), result.Metadata.RequestId, null)
            : new WorkbenchOutcome(null, result.Metadata.RequestId, JsonSerializer.SerializeToElement(result.Value, response));

    // The element already carries the contract's names and enum forms; this only indents it.
    private static string Template(JsonElement element) => Shared.JsonText.Indented(element);
}

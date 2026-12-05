using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

/// <summary>API key management.</summary>
public sealed class ApiKeysModel(LeanCorpusSecurityService security, JsonlAuditPublisher audit) : StudioPageModel
{
    /// <summary>Keys, newest first.</summary>
    public IReadOnlyList<ApiKeySummary> Keys { get; private set; } = [];

    /// <summary>A key created by this request, shown once.</summary>
    public CreatedApiKey? Created { get; private set; }

    /// <summary>Shows the keys.</summary>
    public void OnGet() => Load();

    /// <summary>Creates a key.</summary>
    public async Task OnPostCreateAsync(string name, string role, int? expiresInDays)
    {
        DateTimeOffset? expires = expiresInDays is > 0 ? DateTimeOffset.UtcNow.AddDays(expiresInDays.Value) : null;
        string createdBy = User.Identity?.Name ?? "studio";
        (CreatedApiKey? created, string? error) = security.CreateApiKey(name?.Trim() ?? string.Empty, role, createdBy, expires);
        SecurityResult result = created is null ? new SecurityResult(false, error) : new SecurityResult(true);
        await AuditAsync(audit, OperationKind.ManageSecurity, Caller, result, created is null ? $"create API key {name}" : $"create API key {created.Summary.Id} ({name}) as {role}").ConfigureAwait(false);
        Created = created;
        if (created is null)
            Error = error;
        Load();
    }

    /// <summary>Revokes a key.</summary>
    public async Task OnPostRevokeAsync(string id)
    {
        SecurityResult result = security.RevokeApiKey(id);
        await AuditAsync(audit, OperationKind.ManageSecurity, Caller, result, $"revoke API key {id}").ConfigureAwait(false);
        Show(result, $"Revoked API key {id}.");
        Load();
    }

    private void Load() => Keys = security.ListApiKeys().OrderByDescending(static key => key.CreatedUtc).ToArray();
}

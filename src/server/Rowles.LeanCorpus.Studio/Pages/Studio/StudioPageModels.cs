using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Authentication;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

/// <summary>Shared helpers for Studio pages.</summary>
public abstract class StudioPageModel : PageModel
{
    /// <summary>Status message from the last action.</summary>
    public string? Message { get; protected set; }

    /// <summary>Error from the last action.</summary>
    public string? Error { get; protected set; }

    /// <summary>The signed-in caller, as the Server sees it.</summary>
    protected CallerIdentity Caller => User.Identity?.IsAuthenticated == true
        ? new CallerIdentity(
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "authenticated",
            User.Identity.AuthenticationType,
            User.FindAll(ClaimTypes.Role).Select(static claim => claim.Value).ToArray(),
            true)
        : CallerIdentity.Anonymous;

    /// <summary>Records a Studio security action in the audit log.</summary>
    protected ValueTask AuditAsync(JsonlAuditPublisher audit, OperationKind operation, CallerIdentity caller, SecurityResult result, string detail) =>
        audit.PublishSecurityEventAsync(operation, caller, result.Succeeded, result.Succeeded ? null : "rejected", detail, HttpContext.RequestAborted);

    /// <summary>Applies a result to the status message.</summary>
    protected void Show(SecurityResult result, string success)
    {
        if (result.Succeeded)
            Message = success;
        else
            Error = result.Error;
    }
}

/// <summary>Server overview.</summary>
public sealed class IndexModel(IHealthService health, IIndexService indices) : StudioPageModel
{
    /// <summary>Health, if readable.</summary>
    public HealthResponse? Health { get; private set; }

    /// <summary>Index count, if readable.</summary>
    public int? IndexCount { get; private set; }

    /// <summary>Total live documents across indices.</summary>
    public long DocumentCount { get; private set; }

    /// <summary>Loads the overview.</summary>
    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Health = (await health.GetHealthAsync(cancellationToken).ConfigureAwait(false)).Value;
        ServiceResult<IReadOnlyList<IndexSummary>> list = await indices.ListAsync(cancellationToken).ConfigureAwait(false);
        if (list.Value is { } summaries)
        {
            IndexCount = summaries.Count;
            DocumentCount = summaries.Sum(static summary => summary.DocumentCount);
        }
    }
}

/// <summary>Local user sign-in.</summary>
public sealed class SignInModel(LeanCorpusSecurityService security, LeanCorpusUserService users, JsonlAuditPublisher audit) : StudioPageModel
{
    /// <summary>User name.</summary>
    [BindProperty]
    public string? UserName { get; set; }

    /// <summary>Password; never echoed back.</summary>
    [BindProperty]
    public string? Password { get; set; }

    /// <summary>Local return URL.</summary>
    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    /// <summary>Whether no user exists yet.</summary>
    public bool SetupPending => !security.HasUsers;

    /// <summary>Shows the form.</summary>
    public void OnGet()
    {
    }

    /// <summary>Verifies the password and signs in.</summary>
    public async Task<IActionResult> OnPostAsync()
    {
        string userName = UserName?.Trim() ?? string.Empty;
        SignInOutcome outcome = await users.PasswordSignInAsync(userName, Password ?? string.Empty).ConfigureAwait(false);
        Password = null;
        CallerIdentity attempted = new(LeanCorpusUser.IdFor(userName), LeanCorpusAuthenticationDefaults.CookieScheme, [], false);
        if (!outcome.Succeeded)
        {
            string failure = outcome.IsLockedOut ? "locked_out" : "invalid_credentials";
            await audit.PublishSecurityEventAsync(OperationKind.SignIn, attempted, false, failure, null, HttpContext.RequestAborted).ConfigureAwait(false);
            Error = outcome.IsLockedOut ? "The account is temporarily locked. Try again later." : "The user name or password is incorrect.";
            return Page();
        }

        await audit.PublishSecurityEventAsync(OperationKind.SignIn, attempted with { Roles = [outcome.Role!], IsAuthenticated = true }, true, null, null, HttpContext.RequestAborted).ConfigureAwait(false);
        return LocalRedirect(Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : LeanCorpusStudioServiceCollectionExtensions.BasePath);
    }
}

/// <summary>Signs out.</summary>
public sealed class SignOutModel(LeanCorpusUserService users) : StudioPageModel
{
    /// <summary>Shows the confirmation form.</summary>
    public void OnGet()
    {
    }

    /// <summary>Clears the Studio cookie.</summary>
    public async Task<IActionResult> OnPostAsync()
    {
        await users.SignOutAsync().ConfigureAwait(false);
        return LocalRedirect(LeanCorpusStudioServiceCollectionExtensions.BasePath + "/sign-in");
    }
}

/// <summary>Access denied.</summary>
public sealed class DeniedModel : StudioPageModel
{
    /// <summary>Shows the page.</summary>
    public void OnGet()
    {
    }
}

/// <summary>First-run setup with the single-use token logged by the server.</summary>
public sealed class SetupModel(LeanCorpusSecurityService security, LeanCorpusUserService users, JsonlAuditPublisher audit) : StudioPageModel
{
    /// <summary>Setup token from the server log.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Token { get; set; }

    /// <summary>Administrator user name.</summary>
    [BindProperty]
    public string? UserName { get; set; }

    /// <summary>Administrator password; never echoed back.</summary>
    [BindProperty]
    public string? Password { get; set; }

    /// <summary>Password confirmation.</summary>
    [BindProperty]
    public string? ConfirmPassword { get; set; }

    /// <summary>Minimum password length.</summary>
    public int MinimumPasswordLength => security.Options.MinimumPasswordLength;

    /// <summary>Shows the form, or sends the user to sign-in once setup is done.</summary>
    public IActionResult OnGet() => security.IsSetupPending
        ? Page()
        : LocalRedirect(LeanCorpusStudioServiceCollectionExtensions.BasePath + "/sign-in");

    /// <summary>Creates the first administrator and signs in.</summary>
    public async Task<IActionResult> OnPostAsync()
    {
        if (!security.IsSetupPending)
            return LocalRedirect(LeanCorpusStudioServiceCollectionExtensions.BasePath + "/sign-in");
        string userName = UserName?.Trim() ?? string.Empty;
        string password = Password ?? string.Empty;
        bool confirmed = string.Equals(password, ConfirmPassword, StringComparison.Ordinal);
        Password = ConfirmPassword = null;
        if (!confirmed)
        {
            Error = "The passwords do not match.";
            return Page();
        }

        SecurityResult result = await users.CompleteSetupAsync(Token ?? string.Empty, userName, password).ConfigureAwait(false);
        CallerIdentity caller = new(LeanCorpusUser.IdFor(userName), "setup-token", [], false);
        await AuditAsync(audit, OperationKind.ManageSecurity, caller, result, "first administrator setup").ConfigureAwait(false);
        if (!result.Succeeded)
        {
            Error = result.Error;
            return Page();
        }

        await users.PasswordSignInAsync(userName, password).ConfigureAwait(false);
        return LocalRedirect(LeanCorpusStudioServiceCollectionExtensions.BasePath);
    }
}

/// <summary>Local user management.</summary>
public sealed class UsersModel(LeanCorpusUserService users, JsonlAuditPublisher audit) : StudioPageModel
{
    /// <summary>Users.</summary>
    public IReadOnlyList<SecurityUserSummary> Users { get; private set; } = [];

    /// <summary>Minimum password length.</summary>
    public int MinimumPasswordLength => users.Options.MinimumPasswordLength;

    /// <summary>Shows the users.</summary>
    public void OnGet() => Users = users.ListUsers();

    /// <summary>Creates a user.</summary>
    public async Task OnPostCreateAsync(string userName, string password, string role)
    {
        SecurityResult result = await users.CreateUserAsync(userName?.Trim() ?? string.Empty, password ?? string.Empty, role).ConfigureAwait(false);
        await AuditAsync(audit, OperationKind.ManageSecurity, Caller, result, $"create user {userName} as {role}").ConfigureAwait(false);
        Show(result, $"Created user {userName}.");
        Users = users.ListUsers();
    }

    /// <summary>Changes a user's role.</summary>
    public async Task OnPostRoleAsync(string userName, string role)
    {
        SecurityResult result = await users.SetRoleAsync(userName, role).ConfigureAwait(false);
        await AuditAsync(audit, OperationKind.ManageSecurity, Caller, result, $"set role of {userName} to {role}").ConfigureAwait(false);
        Show(result, $"{userName} is now {role}.");
        Users = users.ListUsers();
    }

    /// <summary>Sets a new password, which also ends the user's sessions and clears lockout.</summary>
    public async Task OnPostPasswordAsync(string userName, string password)
    {
        SecurityResult result = await users.SetPasswordAsync(userName, password ?? string.Empty).ConfigureAwait(false);
        await AuditAsync(audit, OperationKind.ManageSecurity, Caller, result, $"reset password of {userName}").ConfigureAwait(false);
        Show(result, $"Password changed for {userName}.");
        Users = users.ListUsers();
    }

    /// <summary>Deletes a user.</summary>
    public async Task OnPostDeleteAsync(string userName)
    {
        SecurityResult result = await users.DeleteUserAsync(userName).ConfigureAwait(false);
        await AuditAsync(audit, OperationKind.ManageSecurity, Caller, result, $"delete user {userName}").ConfigureAwait(false);
        Show(result, $"Deleted user {userName}.");
        Users = users.ListUsers();
    }
}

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

/// <summary>Audit log viewer.</summary>
public sealed class AuditModel(AuditLogReader reader) : StudioPageModel
{
    /// <summary>Records, newest first.</summary>
    public IReadOnlyList<AuditRecord> Records { get; private set; } = [];

    /// <summary>Subject filter.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Subject { get; set; }

    /// <summary>Operation filter.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Operation { get; set; }

    /// <summary>Index filter.</summary>
    [BindProperty(SupportsGet = true)]
    public string? IndexName { get; set; }

    /// <summary>Show only failures.</summary>
    [BindProperty(SupportsGet = true)]
    public bool FailuresOnly { get; set; }

    /// <summary>Loads the records.</summary>
    public void OnGet() => Records = reader.ReadRecent(500, new AuditQuery(
        string.IsNullOrWhiteSpace(Subject) ? null : Subject.Trim(),
        string.IsNullOrWhiteSpace(Operation) ? null : Operation.Trim(),
        string.IsNullOrWhiteSpace(IndexName) ? null : IndexName.Trim(),
        FailuresOnly));
}

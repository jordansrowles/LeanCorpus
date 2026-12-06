using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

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

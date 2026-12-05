using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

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

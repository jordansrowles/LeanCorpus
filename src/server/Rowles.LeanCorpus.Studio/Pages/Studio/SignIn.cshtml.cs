using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Authentication;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

/// <summary>Local user sign-in.</summary>
public sealed class SignInModel(LeanCorpusSecurityService security, LeanCorpusUserService users, JsonlAuditPublisher audit, SignInRateLimiter limiter) : StudioPageModel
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
        CallerIdentity attempted = new(LeanCorpusUser.IdFor(userName), LeanCorpusAuthenticationDefaults.CookieScheme, [], false);
        // Admission comes first, so a refused attempt costs no password hashing.
        using System.Threading.RateLimiting.RateLimitLease lease = await limiter.AcquireAsync(HttpContext.Connection.RemoteIpAddress, HttpContext.RequestAborted).ConfigureAwait(false);
        if (!lease.IsAcquired)
        {
            Password = null;
            await audit.PublishSecurityEventAsync(OperationKind.SignIn, attempted, false, "rate_limited", null, HttpContext.RequestAborted).ConfigureAwait(false);
            Error = "Too many sign-in attempts. Wait a minute, then try again.";
            if (lease.TryGetMetadata(System.Threading.RateLimiting.MetadataName.RetryAfter, out TimeSpan retryAfter))
                Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status429TooManyRequests;
            return Page();
        }

        SignInOutcome outcome = await users.PasswordSignInAsync(userName, Password ?? string.Empty).ConfigureAwait(false);
        Password = null;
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

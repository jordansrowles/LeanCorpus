using System.Security.Claims;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Models;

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

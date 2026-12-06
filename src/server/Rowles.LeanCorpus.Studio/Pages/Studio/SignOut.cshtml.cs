using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.Server.Security;

namespace Rowles.LeanCorpus.Studio.Pages.Studio;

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

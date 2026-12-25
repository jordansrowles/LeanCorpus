namespace Rowles.LeanCorpus.Server.Studio.Components.Shared;

/// <summary>Studio addresses, relative to the document base.</summary>
internal static class StudioAddresses
{
    /// <summary>The Studio home page.</summary>
    internal const string Home = "studio";

    /// <summary>The sign-in page.</summary>
    internal const string SignIn = "studio/sign-in";

    /// <summary>
    /// Returns a return address only when it is a Studio page on this server, so a crafted sign-in link cannot send
    /// the user elsewhere afterwards.
    /// </summary>
    internal static string LocalReturn(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl)
            || returnUrl[0] != '/'
            || returnUrl.StartsWith("//", StringComparison.Ordinal)
            || returnUrl.StartsWith("/\\", StringComparison.Ordinal)
            || returnUrl.Any(char.IsControl)
            || !(returnUrl.Equals(LeanCorpusStudioServiceCollectionExtensions.BasePath, StringComparison.OrdinalIgnoreCase)
                || returnUrl.StartsWith(LeanCorpusStudioServiceCollectionExtensions.BasePath + "/", StringComparison.OrdinalIgnoreCase)
                || returnUrl.StartsWith(LeanCorpusStudioServiceCollectionExtensions.BasePath + "?", StringComparison.OrdinalIgnoreCase)))
            return Home;
        return returnUrl.TrimStart('/');
    }
}

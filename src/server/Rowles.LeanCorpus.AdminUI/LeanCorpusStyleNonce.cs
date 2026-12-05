using Microsoft.AspNetCore.Http;

namespace Rowles.LeanCorpus.AdminUI;

/// <summary>
/// The per-request nonce on the Admin UI's style blocks, so that a host's Content-Security-Policy can allow them with
/// <c>style-src 'nonce-value'</c> instead of <c>'unsafe-inline'</c>. A host that sends such a policy stores the same
/// nonce in <see cref="HttpContext.Items"/> under <see cref="ItemKey"/> before the page renders.
/// </summary>
public static class LeanCorpusStyleNonce
{
    /// <summary>The <see cref="HttpContext.Items"/> key holding the nonce.</summary>
    public const string ItemKey = "LeanCorpus.StyleNonce";

    /// <summary>Gets the nonce for the current request, or <see langword="null"/> when the host sets none.</summary>
    public static string? Get(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(ItemKey, out object? nonce) ? nonce as string : null;
    }
}

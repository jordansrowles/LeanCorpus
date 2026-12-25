using System.Net;

namespace Rowles.LeanCorpus.Server.Security.Hosting;

/// <summary>Refuses plain HTTP listeners on non-loopback addresses unless insecure HTTP is explicitly allowed.</summary>
public static class ListenerExposureGuard
{
    /// <summary>Returns the listeners that would expose plain HTTP beyond the local machine.</summary>
    public static IReadOnlyList<string> FindInsecureListeners(IEnumerable<string> listeners)
    {
        ArgumentNullException.ThrowIfNull(listeners);
        List<string> insecure = [];
        foreach (string listener in listeners)
        {
            if (string.IsNullOrWhiteSpace(listener))
                continue;
            string trimmed = listener.Trim();
            if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsLoopback(trimmed))
                insecure.Add(trimmed);
        }
        return insecure;
    }

    /// <summary>Throws when any listener would expose plain HTTP beyond the local machine and insecure HTTP is not allowed.</summary>
    public static void Validate(IEnumerable<string> listeners, bool allowInsecureHttp)
    {
        if (allowInsecureHttp)
            return;
        IReadOnlyList<string> insecure = FindInsecureListeners(listeners);
        if (insecure.Count > 0)
            throw new InvalidOperationException(
                $"LeanCorpus Server refuses plain HTTP on non-loopback listeners ({string.Join(", ", insecure)}). " +
                "Configure HTTPS, or set LeanCorpus:Security:AllowInsecureHttp=true when a TLS-terminating proxy protects the server.");
    }

    private static bool IsLoopback(string listener)
    {
        // Kestrel wildcard forms ("http://*:5080", "http://+:5080") are not valid URIs for every parser; treat them as public.
        string authority = listener["http://".Length..];
        int slash = authority.IndexOf('/');
        if (slash >= 0)
            authority = authority[..slash];
        string host = authority;
        if (host.StartsWith('['))
        {
            int close = host.IndexOf(']');
            host = close > 0 ? host[1..close] : host;
        }
        else
        {
            int colon = host.LastIndexOf(':');
            if (colon >= 0)
                host = host[..colon];
        }
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address);
    }
}

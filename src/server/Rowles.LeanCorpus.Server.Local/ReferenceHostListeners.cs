using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Rowles.LeanCorpus.Server.Local;

/// <summary>
/// Binds the reference host's listeners. Browser listeners serve Studio and REST; gRPC listeners accept only HTTP/2.
/// </summary>
/// <remarks>
/// Without TLS, Kestrel cannot negotiate HTTP/2 on a listener that also accepts HTTP/1.1, so it falls back to HTTP/1.1
/// and gRPC calls fail. A plain HTTP gRPC listener is therefore HTTP/2 only (prior knowledge, as gRPC clients use). An
/// HTTPS listener negotiates the protocol through ALPN, so it serves both browsers and gRPC.
/// </remarks>
internal static class ReferenceHostListeners
{
    /// <summary>The default browser listeners, for Studio and REST.</summary>
    internal static readonly string[] DefaultListeners = Loopback(5080);

    /// <summary>The default plain HTTP/2 listeners for gRPC.</summary>
    internal static readonly string[] DefaultGrpcListeners = Loopback(5081);

    // Plain HTTP is the default only on loopback; ListenerExposureGuard refuses it on any other address unless acknowledged.
    private static string[] Loopback(int port) =>
        [$"{Uri.UriSchemeHttp}://127.0.0.1:{port}", $"{Uri.UriSchemeHttp}://[::1]:{port}"];

    /// <summary>Binds every listener on <paramref name="kestrel"/>.</summary>
    /// <exception cref="InvalidOperationException">A listener is not a valid http or https address.</exception>
    internal static void Configure(KestrelServerOptions kestrel, IEnumerable<string> listeners, IEnumerable<string> grpcListeners)
    {
        foreach (string listener in listeners)
            Listen(kestrel, listener, grpcOnly: false);
        foreach (string listener in grpcListeners)
            Listen(kestrel, listener, grpcOnly: true);
    }

    private static void Listen(KestrelServerOptions kestrel, string listener, bool grpcOnly)
    {
        (bool https, string host, int port) = Parse(listener);
        // HTTPS negotiates HTTP/1.1 or HTTP/2 per connection; plain HTTP cannot, so a gRPC listener there is HTTP/2 only.
        // Cleartext HTTP/2 needs prior knowledge, which browsers never use, so a plain browser listener speaks HTTP/1.1 only.
        HttpProtocols protocols = https ? HttpProtocols.Http1AndHttp2 : grpcOnly ? HttpProtocols.Http2 : HttpProtocols.Http1;
        void Configure(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions options)
        {
            options.Protocols = protocols;
            if (https)
                options.UseHttps();
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            kestrel.ListenLocalhost(port, Configure);
        else if (host is "*" or "+")
            kestrel.ListenAnyIP(port, Configure);
        else if (IPAddress.TryParse(host, out IPAddress? address))
            kestrel.Listen(address, port, Configure);
        else
            throw new InvalidOperationException($"Listener '{listener}' must use an IP address, localhost, '*' or '+' as its host.");
    }

    private static (bool Https, string Host, int Port) Parse(string listener)
    {
        string trimmed = listener.Trim();
        bool https;
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            https = true;
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            https = false;
        else
            throw new InvalidOperationException($"Listener '{listener}' must start with http:// or https://.");

        string authority = trimmed[(https ? "https://".Length : "http://".Length)..].TrimEnd('/');
        int colon = authority.LastIndexOf(':');
        if (colon < 0 || authority.IndexOf('/') >= 0 || !int.TryParse(authority[(colon + 1)..], out int port) || port is < 0 or > 65535)
            throw new InvalidOperationException($"Listener '{listener}' must name a host and port, for example http://127.0.0.1:5080.");
        string host = authority[..colon];
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        return (https, host, port);
    }
}

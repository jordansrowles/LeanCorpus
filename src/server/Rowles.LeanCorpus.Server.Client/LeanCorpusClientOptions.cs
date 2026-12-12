using Grpc.Net.Client;

namespace Rowles.LeanCorpus.Server.Client;

/// <summary>Options for <see cref="LeanCorpusClient"/>.</summary>
public sealed class LeanCorpusClientOptions
{
    /// <summary>Server address, for example <c>https://search.example:5443</c> or <c>http://127.0.0.1:5080</c>.</summary>
    public required Uri Address { get; init; }

    /// <summary>API key created in Studio, sent as <c>authorization: ApiKey &lt;key&gt;</c>.</summary>
    public string? ApiKey { get; init; }

    /// <summary>Optional channel options, for example a custom <see cref="HttpMessageHandler"/> or message size limits.</summary>
    public GrpcChannelOptions? ChannelOptions { get; init; }
}

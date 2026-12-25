using System.Runtime.CompilerServices;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Client;

/// <summary>
/// gRPC client for LeanCorpus Server. One instance owns one HTTP/2 channel and is safe to share; dispose it when the
/// application stops.
/// </summary>
public sealed class LeanCorpusClient : IDisposable
{
    private readonly GrpcChannel _channel;

    /// <summary>Creates a client for <paramref name="options"/>.</summary>
    public LeanCorpusClient(LeanCorpusClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _channel = GrpcChannel.ForAddress(options.Address, options.ChannelOptions ?? new GrpcChannelOptions());
        CallInvoker invoker = _channel.CreateCallInvoker();
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            string header = "ApiKey " + options.ApiKey;
            invoker = invoker.Intercept(metadata =>
            {
                metadata.Add("authorization", header);
                return metadata;
            });
        }
        Search = new SearchService.SearchServiceClient(invoker);
        Documents = new DocumentService.DocumentServiceClient(invoker);
        Indices = new IndexService.IndexServiceClient(invoker);
        Inspection = new InspectionService.InspectionServiceClient(invoker);
        Operations = new OperationService.OperationServiceClient(invoker);
        Diagnostics = new DiagnosticsService.DiagnosticsServiceClient(invoker);
        Health = new HealthService.HealthServiceClient(invoker);
    }

    /// <summary>Creates a client for an address and optional API key.</summary>
    public LeanCorpusClient(Uri address, string? apiKey = null)
        : this(new LeanCorpusClientOptions { Address = address, ApiKey = apiKey })
    {
    }

    /// <summary>Search, explain and scan.</summary>
    public SearchService.SearchServiceClient Search { get; }

    /// <summary>Bulk writes and streaming ingest.</summary>
    public DocumentService.DocumentServiceClient Documents { get; }

    /// <summary>Index management and maintenance.</summary>
    public IndexService.IndexServiceClient Indices { get; }

    /// <summary>Bounded inspection resources.</summary>
    public InspectionService.InspectionServiceClient Inspection { get; }

    /// <summary>Gets the client that starts, follows and cancels long-running operations.</summary>
    public OperationService.OperationServiceClient Operations { get; }

    /// <summary>Gets the client that reads the slow-query log and search analytics.</summary>
    public DiagnosticsService.DiagnosticsServiceClient Diagnostics { get; }

    /// <summary>Health and readiness.</summary>
    public HealthService.HealthServiceClient Health { get; }

    /// <summary>
    /// Reads every batch of a scan. When the server ends a long scan because it reached its maximum duration, the scan
    /// is resumed from the last cursor (on a fresh snapshot) up to <paramref name="maximumResumes"/> times.
    /// </summary>
    public async IAsyncEnumerable<ScanBatch> ScanAsync(
        ScanRequest request,
        int maximumResumes = 8,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ScanRequest current = request.Clone();
        int resumes = 0;
        while (true)
        {
            using AsyncServerStreamingCall<ScanBatch> call = Search.Scan(current, cancellationToken: cancellationToken);
            IAsyncEnumerator<ScanBatch> batches = call.ResponseStream.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            bool expired = false;
            try
            {
                while (true)
                {
                    ScanBatch batch;
                    try
                    {
                        if (!await batches.MoveNextAsync().ConfigureAwait(false))
                            yield break;
                        batch = batches.Current;
                    }
                    catch (RpcException exception) when (LeanCorpusFailure.FromException(exception).Code == "scan_expired" && resumes < maximumResumes)
                    {
                        expired = true;
                        break;
                    }
                    if (!batch.CursorJson.IsEmpty)
                        current.SearchAfterJson = batch.CursorJson;
                    yield return batch;
                }
            }
            finally
            {
                await batches.DisposeAsync().ConfigureAwait(false);
            }
            if (!expired)
                yield break;
            resumes++;
        }
    }

    /// <summary>
    /// Streams ingest batches and yields one acknowledgement per batch, in order. Up to
    /// <paramref name="maximumInFlight"/> batches are sent ahead of their acknowledgements.
    /// </summary>
    /// <remarks>
    /// If enumerating <paramref name="batches"/> throws, the call is cancelled and that exception is rethrown to the
    /// caller. Batches already acknowledged stay applied; resend the rest with their idempotency keys.
    /// </remarks>
    public async IAsyncEnumerable<IngestAck> IngestAsync(
        IAsyncEnumerable<IngestBatch> batches,
        int maximumInFlight = 4,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumInFlight, 1);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using AsyncDuplexStreamingCall<IngestBatch, IngestAck> call = Documents.Ingest(cancellationToken: stop.Token);
        SemaphoreSlim window = new(maximumInFlight, maximumInFlight);
        Task sender = SendAsync();
        try
        {
            IAsyncEnumerator<IngestAck> responses = call.ResponseStream.ReadAllAsync(stop.Token).GetAsyncEnumerator(stop.Token);
            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = await responses.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        // Only a failed producer cancels the call while the caller has not: surface its exception
                        // instead of the cancellation it caused.
                        await sender.ConfigureAwait(false);
                        throw;
                    }
                    if (!more)
                        break;
                    window.Release();
                    yield return responses.Current;
                }
            }
            finally
            {
                await responses.DisposeAsync().ConfigureAwait(false);
            }
            await sender.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            // The sender's outcome was already observed above, or the caller abandoned the stream.
            await sender.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            window.Dispose();
        }

        async Task SendAsync()
        {
            IAsyncEnumerator<IngestBatch> producer = batches.GetAsyncEnumerator(stop.Token);
            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = await producer.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception) when (!stop.IsCancellationRequested)
                    {
                        // The request stream would never complete: the server would wait for another batch and the
                        // reader for another acknowledgement. Cancelling the call ends both.
                        await stop.CancelAsync().ConfigureAwait(false);
                        throw;
                    }
                    if (!more)
                        break;
                    await window.WaitAsync(stop.Token).ConfigureAwait(false);
                    await call.RequestStream.WriteAsync(producer.Current, stop.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                await producer.DisposeAsync().ConfigureAwait(false);
            }
            await call.RequestStream.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _channel.Dispose();
}

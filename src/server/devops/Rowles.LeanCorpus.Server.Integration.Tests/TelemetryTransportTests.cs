using System.Net;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.LeanCorpus.Server.Client;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class TelemetryTransportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OperatorsReadTelemetryAndOnlyAdministratorsSwitchItOrReadTraces()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient viewer = host.CreateHttpClient(LeanCorpusRoles.Viewer);
        using HttpClient @operator = host.CreateHttpClient(LeanCorpusRoles.Operator);
        using HttpClient administrator = host.CreateHttpClient(LeanCorpusRoles.Administrator);

        await SendAsync(viewer, HttpMethod.Get, "/v1/diagnostics/telemetry", HttpStatusCode.Forbidden);
        using (JsonDocument off = await SendAsync(@operator, HttpMethod.Get, "/v1/diagnostics/telemetry", HttpStatusCode.OK))
        {
            JsonElement status = off.RootElement.GetProperty("value");
            Assert.False(status.GetProperty("enabled").GetBoolean());
            Assert.True(status.GetProperty("allowedByHost").GetBoolean());
            Assert.Equal(10_000, status.GetProperty("intervalMilliseconds").GetDouble());
        }
        using (JsonDocument empty = await SendAsync(@operator, HttpMethod.Get, "/v1/diagnostics/telemetry/series", HttpStatusCode.OK))
            Assert.Equal(0, empty.RootElement.GetProperty("value").GetProperty("series").GetArrayLength());

        using (JsonDocument denied = await SendAsync(@operator, HttpMethod.Post, "/v1/diagnostics/telemetry:enable", HttpStatusCode.Forbidden))
            Assert.Equal("forbidden", denied.RootElement.GetProperty("failure").GetProperty("code").GetString());
        using (JsonDocument on = await SendAsync(administrator, HttpMethod.Post, "/v1/diagnostics/telemetry:enable", HttpStatusCode.OK))
            Assert.True(on.RootElement.GetProperty("value").GetProperty("enabled").GetBoolean());

        await SendAsync(@operator, HttpMethod.Get, "/v1/indices", HttpStatusCode.OK);
        using (JsonDocument series = await SendAsync(@operator, HttpMethod.Get, "/v1/diagnostics/telemetry/series?instrument=leancorpus.server&since=2000-01-01T00:00:00Z", HttpStatusCode.OK))
            Assert.True(series.RootElement.GetProperty("value").GetProperty("enabled").GetBoolean());
        await SendAsync(@operator, HttpMethod.Get, "/v1/diagnostics/telemetry/traces", HttpStatusCode.Forbidden);
        using (JsonDocument traces = await SendAsync(administrator, HttpMethod.Get, "/v1/diagnostics/telemetry/traces", HttpStatusCode.OK))
            Assert.Contains(traces.RootElement.GetProperty("value").GetProperty("spans").EnumerateArray(), span => span.GetProperty("name").GetString() == "leancorpus.server.request.list_indexes"
                && span.GetProperty("sourceVersion").GetString() == "1.0.0-preview.1");

        using (JsonDocument off = await SendAsync(administrator, HttpMethod.Post, "/v1/diagnostics/telemetry:disable", HttpStatusCode.OK))
            Assert.False(off.RootElement.GetProperty("value").GetProperty("enabled").GetBoolean());

        AuditLogReader reader = host.Services.GetRequiredService<AuditLogReader>();
        IReadOnlyList<AuditRecord> records = await WaitForAuditAsync(reader, static records => records.Any(record => record.Operation == "DisableTelemetry"));
        Assert.Single(records, record => record.Operation == "EnableTelemetry" && record.Succeeded);
        Assert.Single(records, record => record.Operation == "EnableTelemetry" && record.FailureCode == "forbidden");
        Assert.Single(records, record => record.Operation == "DisableTelemetry" && record.Succeeded);
        // Telemetry reads are polled; successful reads are not audited unless the host asks for read auditing.
        Assert.DoesNotContain(records, record => record.Operation == "ReadTelemetry" && record.Succeeded);
    }

    [Fact]
    public async Task GrpcSwitchesTelemetryAndReturnsTypedReadings()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http2, secured: true);
        using LeanCorpusClient @operator = host.CreateGrpcClient(LeanCorpusRoles.Operator);
        using LeanCorpusClient administrator = host.CreateGrpcClient(LeanCorpusRoles.Administrator);

        Assert.False((await @operator.Diagnostics.GetTelemetryStatusAsync(new Empty(), cancellationToken: Ct)).Enabled);
        RpcException denied = await Assert.ThrowsAsync<RpcException>(async () => await @operator.Diagnostics.SetTelemetryAsync(new V1.SetTelemetryRequest { Enabled = true }, cancellationToken: Ct));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);

        V1.TelemetryStatusResponse on = await administrator.Diagnostics.SetTelemetryAsync(new V1.SetTelemetryRequest { Enabled = true }, cancellationToken: Ct);
        Assert.True(on.Enabled);
        Assert.NotEmpty(on.CollectingSinceUtc);
        V1.TelemetrySeriesResponse series = await @operator.Diagnostics.GetTelemetrySeriesAsync(new V1.TelemetrySeriesRequest { Instrument = "leancorpus.server" }, cancellationToken: Ct);
        Assert.True(series.Enabled);
        RpcException badSince = await Assert.ThrowsAsync<RpcException>(async () => await @operator.Diagnostics.GetTelemetrySeriesAsync(new V1.TelemetrySeriesRequest { SinceUtc = "yesterday" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, badSince.StatusCode);
        await @operator.Indices.ListIndexesAsync(new Empty(), cancellationToken: Ct);
        var traces = await administrator.Diagnostics.GetTelemetryTracesAsync(new Empty(), cancellationToken: Ct);
        Assert.True(traces.Enabled);
        Assert.Contains(traces.Spans, span => span.Name == "leancorpus.server.request.list_indexes"
            && span.HasSourceVersion && span.SourceVersion == "1.0.0-preview.1");

        Assert.False((await administrator.Diagnostics.SetTelemetryAsync(new V1.SetTelemetryRequest { Enabled = false }, cancellationToken: Ct)).Enabled);
    }

    private static async Task<JsonDocument> SendAsync(HttpClient client, HttpMethod method, string path, HttpStatusCode expected)
    {
        using HttpRequestMessage request = new(method, path);
        if (method == HttpMethod.Post)
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.SendAsync(request, Ct);
        string body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {expected}, got {response.StatusCode}: {body}");
        return JsonDocument.Parse(body.Length == 0 ? "{}" : body);
    }

    private static async Task<IReadOnlyList<AuditRecord>> WaitForAuditAsync(AuditLogReader reader, Func<IReadOnlyList<AuditRecord>, bool> condition)
    {
        IReadOnlyList<AuditRecord> records = [];
        for (int attempt = 0; attempt < 100; attempt++)
        {
            records = reader.ReadRecent(100);
            if (condition(records))
                return records;
            await Task.Delay(50, Ct);
        }
        return records;
    }
}

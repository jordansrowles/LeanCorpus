using Rowles.LeanCorpus.Server.Abstractions.Community;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;

namespace Rowles.LeanCorpus.Server.Abstractions.Tests;

[Area(TestArea.Server)]
public sealed class BoundaryTests
{
    [Fact]
    public void UnionCasesRemainUsableFromASeparateConsumerAssembly()
    {
        (OperationRoute Route, RouteTargetKind Kind, string Target)[] routes =
        [
            (new LocalRoute(), RouteTargetKind.Local, "local"),
            (new RemoteRoute("remote-node"), RouteTargetKind.Remote, "remote-node"),
            (new RejectedRoute("not here"), RouteTargetKind.Rejected, "not here"),
        ];
        foreach (var (route, kind, expected) in routes)
        {
            string target = route switch
            {
                LocalRoute => "local",
                RemoteRoute remote => remote.TargetId,
                RejectedRoute rejected => rejected.Reason,
            };
            Assert.Equal(expected, target);
            Assert.Equal(kind, route.TargetKind);
        }
    }

    [Fact]
    public void AbstractionsAssemblyHasNoFrameworkOrPrivateReferences()
    {
        // Only the .NET base libraries.
        Assert.All(typeof(IOperationRouter).Assembly.GetReferencedAssemblies(),
            static assembly => Assert.StartsWith("System.", assembly.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void CommunityDefaultsImplementEveryInterceptionPort()
    {
        Assert.IsAssignableFrom<IOperationRouter>(new CommunityOperationRouter());
        Assert.IsAssignableFrom<IAuthorisationService>(new CommunityAuthorisationService());
        Assert.IsAssignableFrom<IEntitlementEvaluator>(new CommunityEntitlementEvaluator());
        Assert.IsAssignableFrom<IWriteAcknowledgementPolicy>(new CommunityWriteAcknowledgementPolicy());
        Assert.IsAssignableFrom<IIndexLifecycleInterceptor>(new CommunityIndexLifecycleInterceptor());
        Assert.IsAssignableFrom<IAuditPublisher>(new CommunityAuditPublisher());
        Assert.IsAssignableFrom<IConsistencyPolicy>(new CommunityConsistencyPolicy());
        Assert.IsAssignableFrom<IInspectionFilter>(new CommunityInspectionFilter());
        Assert.IsAssignableFrom<IAuthenticationProvider>(new CommunityAuthenticationProvider());
    }

    [Fact]
    public void EndpointCatalogueContainsAllRequiredPorts()
    {
        // Authentication, authorisation, entitlement, routing, consistency, write acknowledgement, lifecycle, inspection and audit.
        string[] expected =
        [
            "Community Public GET /v1/health: Authentication",
            "Community Public GET /v1/ready: Authentication",
            "Community Public GET /v1/indices: Authentication, Authorisation",
            "Community Administrative PUT /v1/indices/{name}: Authentication, Authorisation, Entitlement, Lifecycle, Audit",
            "Community Administrative DELETE /v1/indices/{name}: Authentication, Authorisation, Entitlement, Lifecycle, Audit",
            "Community Administrative PATCH /v1/indices/{name}/settings: Authentication, Authorisation, Entitlement, Audit",
            "Community Public GET /v1/indices/{name}/documents/{documentId}: Authentication, Authorisation",
            "Community Public POST /v1/indices/{name}/documents:mget: Authentication, Authorisation",
            "Community Public POST /v1/indices/{name}/documents:delete-by-query: Authentication, Authorisation, WriteAcknowledgement, Audit",
            "Community Public POST /v1/indices/{name}/documents:bulk: Authentication, Authorisation, Entitlement, Routing, WriteAcknowledgement, Audit",
            "Community Public POST /v1/indices/{name}/refresh: Authentication, Authorisation, Entitlement, Audit",
            "Community Administrative POST /v1/indices/{name}/commit: Authentication, Authorisation, Entitlement, Audit",
            "Community Administrative POST /v1/indices/{name}/forcemerge: Authentication, Authorisation, Entitlement, Audit",
            "Community Public POST /v1/indices/{name}/search: Authentication, Authorisation, Entitlement, Routing, Consistency, Audit",
            "Community Public POST /v1/indices/{name}/explain: Authentication, Authorisation, Entitlement, Routing, Audit",
            "Community Public POST /v1/indices/{name}/count: Authentication, Authorisation, Entitlement, Routing, Audit",
            "Community Public POST /v1/indices/{name}/suggest: Authentication, Authorisation, Entitlement, Routing, Audit",
            "Community Public POST /v1/indices/{name}/rank-eval: Authentication, Authorisation, Entitlement, Routing, Audit",
            "Community Public POST /v1/indices/{name}/query:validate: Authentication, Authorisation, Entitlement, Routing",
            "Community Public POST /v1/indices/{name}/sessions: Authentication, Authorisation, Entitlement, Routing, Audit",
            "Community Public DELETE /v1/indices/{name}/sessions/{sessionId}: Authentication, Authorisation, Entitlement, Routing, Audit",
            "Community Public GET /v1/indices/{name}/schema: Authentication, Authorisation",
            "Community Public POST /v1/indices/{name}/schema:check: Authentication, Authorisation",
            "Community Administrative PUT /v1/indices/{name}/schema: Authentication, Authorisation, Entitlement, Lifecycle, Audit",
            "Community Public GET /v1/capabilities: Authentication",
            "Community Public GET /v1/aliases: Authentication, Authorisation",
            "Community Administrative POST /v1/aliases: Authentication, Authorisation, Audit",
            "Community Administrative POST /v1/indices/{name}/operations:force-merge: Authentication, Authorisation, Audit",
            "Community Administrative POST /v1/indices/{name}/operations:backup: Authentication, Authorisation, Audit",
            "Community Administrative POST /v1/indices/{name}/operations:codec-migration: Authentication, Authorisation, Audit",
            "Community Administrative POST /v1/backups/{backupName}:restore: Authentication, Authorisation, Lifecycle, Audit",
            "Community Administrative GET /v1/diagnostics/slow-queries: Authentication, Authorisation, Audit",
            "Community Administrative GET /v1/indices/{name}/analytics: Authentication, Authorisation, Audit",
            "Community Administrative GET /v1/diagnostics/telemetry: Authentication, Authorisation, Audit",
            "Community Administrative POST /v1/diagnostics/telemetry:enable: Authentication, Authorisation, Audit",
            "Community Administrative POST /v1/diagnostics/telemetry:disable: Authentication, Authorisation, Audit",
            "Community Administrative GET /v1/diagnostics/telemetry/series: Authentication, Authorisation, Audit",
            "Community Administrative GET /v1/diagnostics/telemetry/traces: Authentication, Authorisation, Audit",
            "Community Administrative GET /v1/backups: Authentication, Authorisation",
            "Community Administrative POST /v1/operations:reindex: Authentication, Authorisation, Audit",
            "Community Administrative GET /v1/operations: Authentication, Authorisation",
            "Community Administrative GET /v1/operations/{operationId}: Authentication, Authorisation",
            "Community Administrative POST /v1/operations/{operationId}:cancel: Authentication, Authorisation, Audit",
            "Community Public POST /v1/analyse: Authentication",
            "Community Public POST /v1/indices/{name}/analyse: Authentication, Authorisation",
            "Community Administrative GET /v1/indices/{name}/inspection/terms: Authentication, Authorisation, Inspection, Audit",
            "Community Administrative GET /v1/indices/{name}/inspection/postings: Authentication, Authorisation, Inspection, Audit",
            "Community Administrative GET /v1/indices/{name}/inspection/documents/{documentId}: Authentication, Authorisation, Inspection, Audit",
            "Community Administrative GET /v1/indices/{name}/inspection/commit: Authentication, Authorisation, Inspection, Audit",
            "Community Administrative GET /v1/indices/{name}/inspection/field-statistics: Authentication, Authorisation, Inspection, Audit",
            "Community Public GET /v1/indices/{name}/stats: Authentication, Authorisation",
            "Community Administrative GET /v1/indices/{name}/inspection/{resource}: Authentication, Authorisation, Inspection, Audit",
            "Enterprise Administrative GET /v1/cluster: Authorisation, Entitlement, Audit",
            "Enterprise Administrative GET /v1/indices/{name}/shards: Authorisation, Entitlement, Audit",
            "Enterprise Administrative POST /v1/admin/nodes/{id}:drain: Authorisation, Entitlement, Routing, Audit",
            "Enterprise Administrative POST /v1/admin/shards/{id}:recover: Authorisation, Entitlement, Routing, Audit",
            "Enterprise Administrative GET /v1/admin/license: Authorisation, Entitlement, Audit",
            "Enterprise Administrative POST /v1/admin/license:validate: Authorisation, Entitlement, Audit",
            "Enterprise Administrative POST /v1/admin/snapshots: Authorisation, Entitlement, Audit",
            "Enterprise Administrative POST /v1/admin/snapshots/{id}:restore: Authorisation, Entitlement, Audit",
            "Enterprise Administrative GET /v1/admin/diagnostics: Authorisation, Entitlement, Audit",
        ];
        Assert.Equal(expected,
            ServerEndpointCatalog.All.Select(static endpoint => $"{endpoint.Edition} {endpoint.Access} {endpoint.Method} {endpoint.Route}: {string.Join(", ", endpoint.RequiredPorts)}"));
    }

    [Fact]
    public void SerialiserContextProvidesMetadataForSearchRequests()
    {
        Assert.NotNull(ServerJsonSerialiserContext.Default.SearchRequest);
    }

    [Fact]
    public async Task CommunityConsistencyMapsPrimaryAndRejectsReplica()
    {
        CommunityConsistencyPolicy policy = new();
        OperationContext context = new("request", OperationKind.Search, CallerIdentity.Anonymous, DateTimeOffset.UtcNow);
        foreach (var requested in Enum.GetValues<RequestedConsistency>())
        {
            var decision = await policy.ResolveAsync(context, requested, TestContext.Current.CancellationToken);
            Assert.Equal(requested != RequestedConsistency.Replica, decision.IsAllowed);
            Assert.Equal(new ConsistencyDecision(decision.IsAllowed, RequestedConsistency.Local, decision.Reason), decision);
            Assert.Equal(decision.IsAllowed, decision.Reason is null);
        }
    }
}

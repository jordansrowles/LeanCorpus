using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Reporting;

internal sealed record ReportRequest
{
    public required CheckoutIdentity Checkout { get; init; }

    public string Group { get; init; } = "all";

    public int Top { get; init; } = 10;

    public string? Path { get; init; }

    public bool Strict { get; init; }
}

internal sealed record ReportExecutionResult(CommandResult CommandResult, JsonObject? Document, string? RunDirectory);

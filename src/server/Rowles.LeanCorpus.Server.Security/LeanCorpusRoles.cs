using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Security;

/// <summary>The fixed Community roles. Each role includes every permission of the roles below it.</summary>
public static class LeanCorpusRoles
{
    /// <summary>Read, search and inspect.</summary>
    public const string Viewer = "Viewer";

    /// <summary>Viewer plus document writes and index maintenance.</summary>
    public const string Operator = "Operator";

    /// <summary>Everything, including index lifecycle, users, API keys, audit and settings.</summary>
    public const string Administrator = "Administrator";

    /// <summary>Gets the roles in ascending order of privilege.</summary>
    public static IReadOnlyList<string> All { get; } = [Viewer, Operator, Administrator];

    /// <summary>Normalises a role name to its canonical spelling.</summary>
    /// <returns>The canonical role name, or <see langword="null"/> when the role is not recognised.</returns>
    public static string? Normalise(string? role) => role switch
    {
        _ when string.Equals(role, Viewer, StringComparison.OrdinalIgnoreCase) => Viewer,
        _ when string.Equals(role, Operator, StringComparison.OrdinalIgnoreCase) => Operator,
        _ when string.Equals(role, Administrator, StringComparison.OrdinalIgnoreCase) => Administrator,
        _ => null,
    };

    /// <summary>Returns the privilege rank of a role: 0 for none, 1 Viewer, 2 Operator, 3 Administrator.</summary>
    public static int Rank(string? role) => Normalise(role) switch
    {
        Viewer => 1,
        Operator => 2,
        Administrator => 3,
        _ => 0,
    };

    /// <summary>Returns the highest rank held by any of the supplied roles.</summary>
    public static int HighestRank(IEnumerable<string> roles)
    {
        int highest = 0;
        foreach (string role in roles)
            highest = Math.Max(highest, Rank(role));
        return highest;
    }

    /// <summary>Returns the minimum role rank required for an operation; 0 means anonymous callers are allowed.</summary>
    /// <remarks>Unknown operations require Administrator so that new operations are denied to lesser roles by default.</remarks>
    public static int RequiredRank(OperationKind operation) => operation switch
    {
        OperationKind.ReadHealth or OperationKind.ReadReadiness or OperationKind.SignIn => 0,
        OperationKind.ListIndexes or OperationKind.ReadIndexMetadata or OperationKind.Search or OperationKind.Scan or OperationKind.Inspect => 1,
        OperationKind.WriteDocuments or OperationKind.RefreshIndex or OperationKind.CommitIndex or OperationKind.ForceMergeIndex or OperationKind.ReadOperations or OperationKind.ReadTelemetry => 2,
        _ => 3,
    };
}

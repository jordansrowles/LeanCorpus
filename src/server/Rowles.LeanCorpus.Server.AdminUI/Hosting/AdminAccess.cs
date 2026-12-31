using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.AdminUI.Hosting;

/// <summary>What the current user may do, from the host's policies. Used to show or hide actions only.</summary>
/// <param name="UserName">Display name of the signed-in user, if any.</param>
/// <param name="CanView">Whether the user meets the view policy.</param>
/// <param name="CanOperate">Whether the user meets the operate policy.</param>
/// <param name="CanAdminister">Whether the user meets the administer policy.</param>
/// <param name="Unsupported">Operations the host's services declare unsupported, or <see langword="null"/> when all are.</param>
/// <remarks>Every action is still authorised again when it runs; hiding a control is presentation only.</remarks>
public sealed record AdminAccess(string? UserName, bool CanView, bool CanOperate, bool CanAdminister, IReadOnlySet<OperationKind>? Unsupported = null)
{
    /// <summary>Access for a caller who may do nothing.</summary>
    public static AdminAccess None { get; } = new(null, false, false, false);

    /// <summary>Returns whether the access includes the permission.</summary>
    public bool Allows(AdminPermission permission) => permission switch
    {
        AdminPermission.View => CanView,
        AdminPermission.Operate => CanOperate,
        AdminPermission.Administer => CanAdminister,
        _ => false,
    };

    /// <summary>Returns whether the host's services support the operation, so that a control for it is worth showing.</summary>
    public bool Supports(OperationKind operation) => Unsupported is null || !Unsupported.Contains(operation);
}

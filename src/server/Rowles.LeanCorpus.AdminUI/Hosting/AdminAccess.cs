namespace Rowles.LeanCorpus.AdminUI.Hosting;

/// <summary>What the current user may do, from the host's policies. Used to show or hide actions only.</summary>
/// <param name="UserName">Display name of the signed-in user, if any.</param>
/// <param name="CanView">Whether the user meets the view policy.</param>
/// <param name="CanOperate">Whether the user meets the operate policy.</param>
/// <param name="CanAdminister">Whether the user meets the administer policy.</param>
/// <remarks>Every action is still authorised again when it runs; hiding a control is presentation only.</remarks>
public sealed record AdminAccess(string? UserName, bool CanView, bool CanOperate, bool CanAdminister)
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
}

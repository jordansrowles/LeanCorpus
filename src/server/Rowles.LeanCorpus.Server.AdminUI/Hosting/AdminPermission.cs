namespace Rowles.LeanCorpus.Server.AdminUI.Hosting;

/// <summary>The level of access an Admin UI action needs, mapped to the host's policies.</summary>
public enum AdminPermission
{
    /// <summary>Read indices, statistics and documents, and run searches.</summary>
    View,

    /// <summary>Write documents and run refresh, commit and force merge.</summary>
    Operate,

    /// <summary>Create and delete indices and run other administrative actions.</summary>
    Administer,
}

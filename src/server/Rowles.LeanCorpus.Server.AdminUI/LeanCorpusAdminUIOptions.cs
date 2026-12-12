namespace Rowles.LeanCorpus.Server.AdminUI;

/// <summary>Options for the LeanCorpus Admin UI components.</summary>
public sealed class LeanCorpusAdminUIOptions
{
    /// <summary>Default policy that may view indices, schemas, statistics and run searches.</summary>
    public const string DefaultViewPolicy = "LeanCorpusAdmin.View";

    /// <summary>Default policy that may write documents and run refresh, commit and force merge.</summary>
    public const string DefaultOperatePolicy = "LeanCorpusAdmin.Operate";

    /// <summary>Default policy that may create and delete indices.</summary>
    public const string DefaultAdministerPolicy = "LeanCorpusAdmin.Administer";

    /// <summary>
    /// URL path, without leading or trailing slashes, of the host page that renders <c>LeanCorpusAdmin</c>. Links
    /// between Admin UI views are built under it. Default <c>leancorpus</c>.
    /// </summary>
    public string PathPrefix { get; set; } = "leancorpus";

    /// <summary>Policy required for every view. Defaults to any authenticated user when the host defines none.</summary>
    public string ViewPolicy { get; set; } = DefaultViewPolicy;

    /// <summary>Policy required to write documents and run maintenance. Defaults to any authenticated user when the host defines none.</summary>
    public string OperatePolicy { get; set; } = DefaultOperatePolicy;

    /// <summary>Policy required to create and delete indices. Defaults to any authenticated user when the host defines none.</summary>
    public string AdministerPolicy { get; set; } = DefaultAdministerPolicy;

    /// <summary>Title shown above the index list.</summary>
    public string Title { get; set; } = "LeanCorpus";

    /// <summary>Transport recorded in the audit log for actions taken through the components. Default <c>admin-ui</c>.</summary>
    public string AuditTransport { get; set; } = "admin-ui";

    /// <summary>
    /// Largest NDJSON file the import accepts, in bytes. The file is streamed in batches and never held whole, so this
    /// bounds the upload rather than memory. Default 256 MiB.
    /// </summary>
    public long MaximumImportBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>Returns the normalised prefix.</summary>
    internal string NormalisedPrefix => PathPrefix.Trim('/');
}

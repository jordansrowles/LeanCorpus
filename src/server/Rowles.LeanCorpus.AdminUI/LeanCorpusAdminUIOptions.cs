namespace Rowles.LeanCorpus.AdminUI;

/// <summary>Options for the LeanCorpus Admin UI.</summary>
public sealed class LeanCorpusAdminUIOptions
{
    /// <summary>Default policy that may view indices, schemas, statistics and run searches.</summary>
    public const string DefaultViewPolicy = "LeanCorpusAdmin.View";

    /// <summary>Default policy that may write documents and run refresh, commit and force merge.</summary>
    public const string DefaultOperatePolicy = "LeanCorpusAdmin.Operate";

    /// <summary>Default policy that may create and delete indices.</summary>
    public const string DefaultAdministerPolicy = "LeanCorpusAdmin.Administer";

    /// <summary>URL path prefix for the pages, without leading or trailing slashes. Default <c>leancorpus</c>.</summary>
    public string PathPrefix { get; set; } = "leancorpus";

    /// <summary>Policy required for every page. Defaults to any authenticated user when the host defines none.</summary>
    public string ViewPolicy { get; set; } = DefaultViewPolicy;

    /// <summary>Policy required to write documents and run maintenance. Defaults to any authenticated user when the host defines none.</summary>
    public string OperatePolicy { get; set; } = DefaultOperatePolicy;

    /// <summary>Policy required to create and delete indices. Defaults to any authenticated user when the host defines none.</summary>
    public string AdministerPolicy { get; set; } = DefaultAdministerPolicy;

    /// <summary>
    /// Layout used by the pages. Leave <see langword="null"/> for the built-in layout, or give a view path such as
    /// <c>/Pages/Shared/_Layout.cshtml</c> to render inside the host's own layout.
    /// </summary>
    public string? Layout { get; set; }

    /// <summary>Title shown in the built-in layout's header.</summary>
    public string Title { get; set; } = "LeanCorpus";

    /// <summary>Returns the normalised prefix.</summary>
    internal string NormalisedPrefix => PathPrefix.Trim('/');
}

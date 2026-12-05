using Microsoft.AspNetCore.Mvc;

namespace Rowles.LeanCorpus.AdminUI;

/// <summary>Renders the index table. Hosts can place it in their own pages.</summary>
[ViewComponent(Name = "LeanCorpusIndexList")]
public sealed class LeanCorpusIndexListViewComponent : ViewComponent
{
    /// <summary>Renders the list.</summary>
    public IViewComponentResult Invoke(IndexListModel model) => View(model);
}

/// <summary>Renders index statistics, fields, segments, reader state and maintenance actions.</summary>
[ViewComponent(Name = "LeanCorpusIndexDetails")]
public sealed class LeanCorpusIndexDetailsViewComponent : ViewComponent
{
    /// <summary>Renders the details.</summary>
    public IViewComponentResult Invoke(IndexDetailsModel model) => View(model);
}

/// <summary>Formatting helpers for the views.</summary>
public static class AdminFormat
{
    /// <summary>Formats a byte count with binary units.</summary>
    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.00} GiB",
    };
}

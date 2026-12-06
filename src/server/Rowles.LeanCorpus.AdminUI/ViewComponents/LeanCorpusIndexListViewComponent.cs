using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.AdminUI.Models;

namespace Rowles.LeanCorpus.AdminUI.ViewComponents;

/// <summary>Renders the index table. Hosts can place it in their own pages.</summary>
[ViewComponent(Name = "LeanCorpusIndexList")]
public sealed class LeanCorpusIndexListViewComponent : ViewComponent
{
    /// <summary>Renders the list.</summary>
    public IViewComponentResult Invoke(IndexListModel model) => View(model);
}

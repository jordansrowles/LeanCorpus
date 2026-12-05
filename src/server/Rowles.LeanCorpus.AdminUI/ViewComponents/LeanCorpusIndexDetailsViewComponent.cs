using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.AdminUI.Models;

namespace Rowles.LeanCorpus.AdminUI.ViewComponents;

/// <summary>Renders index statistics, fields, segments, reader state and maintenance actions.</summary>
[ViewComponent(Name = "LeanCorpusIndexDetails")]
public sealed class LeanCorpusIndexDetailsViewComponent : ViewComponent
{
    /// <summary>Renders the details.</summary>
    public IViewComponentResult Invoke(IndexDetailsModel model) => View(model);
}

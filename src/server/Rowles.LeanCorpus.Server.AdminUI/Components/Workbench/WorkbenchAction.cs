using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;

/// <summary>One service call a workbench offers: what it does, who may run it and how its request is written.</summary>
public sealed class WorkbenchAction
{
    internal WorkbenchAction(
        string key,
        string title,
        string description,
        AdminPermission permission,
        string? template,
        bool changesData,
        OperationKind? operation,
        Func<string?, CancellationToken, ValueTask<WorkbenchOutcome>> run)
    {
        Operation = operation;
        Key = key;
        Title = title;
        Description = description;
        Permission = permission;
        Template = template;
        ChangesData = changesData;
        Run = run;
    }

    /// <summary>Stable identifier, used in markup and tests.</summary>
    public string Key { get; }

    /// <summary>Short name shown on the action's button.</summary>
    public string Title { get; }

    /// <summary>What the action does, shown above its request.</summary>
    public string Description { get; }

    /// <summary>The access the action needs. It is checked again by the server when the action runs.</summary>
    public AdminPermission Permission { get; }

    /// <summary>A valid starting request as indented JSON, or <see langword="null"/> when the action takes no request.</summary>
    public string? Template { get; }

    /// <summary>Whether running the action changes data, so the user must confirm it first.</summary>
    public bool ChangesData { get; }

    /// <summary>The operation the action needs from the services, when they may not support it; the action is not offered then.</summary>
    public OperationKind? Operation { get; }

    internal Func<string?, CancellationToken, ValueTask<WorkbenchOutcome>> Run { get; }
}

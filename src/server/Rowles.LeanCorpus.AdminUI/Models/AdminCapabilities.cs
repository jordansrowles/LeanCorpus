namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>What the current user may do, from the host's policies.</summary>
public sealed record AdminCapabilities(bool CanOperate, bool CanAdminister);

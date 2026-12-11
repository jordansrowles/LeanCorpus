using System;

namespace Rowles.LeanCorpus.Annotations;

/// <summary>Schedules a declaration for removal in the owning library version.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum |
    AttributeTargets.Interface | AttributeTargets.Delegate | AttributeTargets.Constructor |
    AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field |
    AttributeTargets.Event, AllowMultiple = false, Inherited = false)]
internal sealed class RemoveInAttribute : Attribute
{
    public RemoveInAttribute(string version) => Version = version;

    public string Version { get; }
}

namespace NativeAbi;

/// <summary>Names the library. The prefix starts every C name; "~" in the other attributes stands for it.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NativeLibraryAttribute(string prefix) : Attribute
{
    public string Prefix => prefix;
    /// <summary>A word to leave out of C type names, normally the product name that the prefix already stands for.</summary>
    public string? Strip { get; set; }
}

/// <summary>Reports an exception type under a status of its own (100 and up) or under a general one.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class NativeStatusMapAttribute(Type exception, int status, string? name = null) : Attribute { public Type Exception => exception; public int Status => status; public string? Name => name; }

/// <summary>Exports a static method under a fixed C name.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NativeExportAttribute(string symbol) : Attribute
{
    public string Symbol => symbol;
    /// <summary>The full name of a projected method this one is used instead of.</summary>
    public string? Replaces { get; set; }
}

/// <summary>Gives a type of this project an opaque C handle type.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class NativeHandleAttribute(string name) : Attribute { public string Name => name; }

/// <summary>Copies a struct by value. A sized struct starts with its own size so fields can be appended later.</summary>
[AttributeUsage(AttributeTargets.Struct)]
internal sealed class NativeStructAttribute(string name) : Attribute { public string Name => name; public bool Sized { get; set; } }

/// <summary>Projects an engine type: constructors, properties and methods become exports with no code here.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class NativeProjectAttribute(Type type, string name) : Attribute
{
    public Type Type => type;
    public string Name => name;
    /// <summary>Limits the projection to these members; "new" means constructors.</summary>
    public string[]? Only { get; set; }
    /// <summary>The function that must be used to release this type instead of the general free.</summary>
    public string? ClosedBy { get; set; }
}

/// <summary>Projects every public type of the assembly that contains <paramref name="anchor"/>.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NativeProjectAssemblyAttribute(Type anchor) : Attribute
{
    public Type Anchor => anchor;
    /// <summary>Namespaces to leave out, with everything below them.</summary>
    public string[]? Except { get; set; }
    /// <summary>Leaves out results with no ownership decision instead of failing the build. For experiments only.</summary>
    public bool SkipUndecided { get; set; }
}

/// <summary>Review the disposal policy for a handle result, or record a behavioural contract for an export.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class NativeContractAttribute(string symbol) : Attribute
{
    public string Symbol => symbol;
    public bool Owns { get; set; }
    public string? Meaning { get; set; }
}

/// <summary>The method calls this delegate synchronously and never retains it.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class NativeSynchronousAttribute : Attribute;

/// <summary>Stores this out value even when the call fails, so a caller can see how far the work got.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class NativeProgressAttribute : Attribute;

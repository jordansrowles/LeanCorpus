using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Rowles.NativeABI.Generator.Model;

namespace Rowles.NativeABI.Generator;

/// <summary>Decides how managed types cross the C boundary. Returns a reason instead of guessing when they cannot.</summary>
internal sealed class TypeMapper
{
    public static readonly SymbolDisplayFormat Full = SymbolDisplayFormat.FullyQualifiedFormat;
    private readonly Dictionary<ITypeSymbol, string> _handles;
    private readonly Dictionary<ITypeSymbol, (string Name, bool Sized)> _structs;
    public readonly SortedDictionary<string, INamedTypeSymbol> UsedEnums = new SortedDictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
    public readonly Dictionary<string, (bool? Owns, string Meaning)> Contracts = new Dictionary<string, (bool?, string)>();
    public bool RequireOwnership;
    /// <summary>A word left out of C type names.</summary>
    public string Strip;
    /// <summary>Every type that something disposable derives from or implements.</summary>
    public HashSet<ITypeSymbol> DisposableBases = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
    public readonly string Prefix;
    public readonly HashSet<string> Dependencies = new HashSet<string>(StringComparer.Ordinal);
    public readonly Dictionary<string, string> PinnedEnums = new Dictionary<string, string>(StringComparer.Ordinal);
    public readonly SortedSet<string> UsedHandles = new SortedSet<string>(StringComparer.Ordinal);

    public TypeMapper(string prefix, Dictionary<ITypeSymbol, string> handles, Dictionary<ITypeSymbol, (string, bool)> structs)
    {
        Prefix = prefix + "_";
        _handles = handles;
        _structs = structs;
    }

    public static string Cs(ITypeSymbol t) => t.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(Full);

    public static string Snake(string name)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '_' || c == '.' || c == '`' || c == '<' || c == '>') { if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_'); continue; }
            bool boundary = i > 0 && char.IsUpper(c) && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])));
            if (boundary && sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>Plain values that are the same bits on both sides.</summary>
    public bool TryPlain(ITypeSymbol t, out string c, out string cs)
    {
        c = null; cs = null;
        switch (t.SpecialType)
        {
            case SpecialType.System_Boolean: c = "bool"; cs = "byte"; return true;
            case SpecialType.System_SByte: c = "int8_t"; cs = "sbyte"; return true;
            case SpecialType.System_Byte: c = "uint8_t"; cs = "byte"; return true;
            case SpecialType.System_Int16: c = "int16_t"; cs = "short"; return true;
            case SpecialType.System_UInt16: c = "uint16_t"; cs = "ushort"; return true;
            case SpecialType.System_Char: c = "uint16_t"; cs = "ushort"; return true;
            case SpecialType.System_Int32: c = "int32_t"; cs = "int"; return true;
            case SpecialType.System_UInt32: c = "uint32_t"; cs = "uint"; return true;
            case SpecialType.System_Int64: c = "int64_t"; cs = "long"; return true;
            case SpecialType.System_UInt64: c = "uint64_t"; cs = "ulong"; return true;
            case SpecialType.System_Single: c = "float"; cs = "float"; return true;
            case SpecialType.System_Double: c = "double"; cs = "double"; return true;
            case SpecialType.System_UIntPtr: c = "size_t"; cs = "nuint"; return true;
            case SpecialType.System_IntPtr: c = "void*"; cs = "nint"; return true;
        }
        if (t.TypeKind == TypeKind.Enum)
        {
            var e = (INamedTypeSymbol)t;
            if (!TryPlain(e.EnumUnderlyingType, out _, out cs)) return false;
            c = EnumName(e);
            UsedEnums[c] = e;
            Dependencies.Add(c);
            return true;
        }
        return false;
    }

    public string EnumName(INamedTypeSymbol e)
    {
        // The support code's own enums are Native* in C#; C does not need the word.
        if (PinnedEnums.TryGetValue(e.GetDocumentationCommentId(), out var pinned)) return pinned;
        var plain = Plain(e, Strip);
        var name = Prefix + Snake(e.ContainingNamespace.ToDisplayString() == "Rowles.NativeABI.Runtime" && plain.StartsWith("Native", StringComparison.Ordinal) ? plain.Substring(6) : plain);
        return UsedEnums.TryGetValue(name, out var other) && !SymbolEqualityComparer.Default.Equals(other, e) ? Prefix + Snake(e.ContainingNamespace.Name + "_" + plain) : name;
    }
    public static string Nested(INamedTypeSymbol t) => t.ContainingType is null ? t.Name : Nested(t.ContainingType) + "_" + t.Name;

    public static string Plain(INamedTypeSymbol t, string strip)
    {
        var name = Nested(t);
        var rest = string.IsNullOrEmpty(strip) ? name : name.Replace(strip, "");
        return rest.Length > 0 && char.IsLetter(rest[0]) ? rest : name;
    }

    public static bool Disposes(ITypeSymbol t) => t.AllInterfaces.Concat(new[] { t }).Any(i => i.Name == "IDisposable" || i.Name == "IAsyncDisposable");

    /// <summary>
    /// Whether freeing a handle to this type could dispose something. If not, owned and borrowed mean the same.
    /// Types outside the scanned assemblies count as disposable unless they are sealed and plainly are not.
    /// </summary>
    public bool CanDispose(ITypeSymbol t) => Disposes(t)
        || t is INamedTypeSymbol { IsSealed: false, IsValueType: false } && (t.ContainingNamespace.ToDisplayString().StartsWith("System", StringComparison.Ordinal) || DisposableBases.Contains(t.OriginalDefinition));

    private string ToManaged(ITypeSymbol t, string expression)
    {
        if (t.SpecialType == SpecialType.System_Boolean) return "(" + expression + " != 0)";
        if (t.SpecialType == SpecialType.System_Char) return "(char)" + expression;
        return t.TypeKind == TypeKind.Enum ? "global::Rowles.NativeABI.Runtime.NativeEnums.From_" + EnumName((INamedTypeSymbol)t) + "(" + expression + ")" : expression;
    }

    private string FromManaged(ITypeSymbol t, string expression)
    {
        if (t.SpecialType == SpecialType.System_Boolean) return "(byte)(" + expression + " ? 1 : 0)";
        if (t.SpecialType == SpecialType.System_Char) return "(ushort)" + expression;
        return t.TypeKind == TypeKind.Enum ? "global::Rowles.NativeABI.Runtime.NativeEnums.To_" + EnumName((INamedTypeSymbol)t) + "(" + expression + ")" : expression;
    }

    private void UseHandle(string name)
    {
        UsedHandles.Add(name);
        Dependencies.Add(name);
    }

    private bool TryHandle(ITypeSymbol t, out string c)
    {
        if (t.SpecialType == SpecialType.System_Object) c = Prefix + "object";
        else if (!_handles.TryGetValue(t.WithNullableAnnotation(NullableAnnotation.None), out c)) return false;
        UseHandle(c);
        return true;
    }

    /// <summary>Lists are always copied into a list handle of their own, so only these can alias a managed object.</summary>
    public bool IsHandle(ITypeSymbol t) => t.SpecialType == SpecialType.System_Object || _handles.ContainsKey(t);

    /// <summary>A list handle owns only its own copy of the list. Nobody would dispose items that have no other owner.</summary>
    public bool IsListOfDisposables(ITypeSymbol t) =>
        !_handles.ContainsKey(t) && TryElement(t, out var element, out _) && IsHandle(element) && CanDispose(element);

    private static bool TryElement(ITypeSymbol t, out ITypeSymbol element, out string shape)
    {
        element = null; shape = null;
        if (t is IArrayTypeSymbol a && a.Rank == 1) { element = a.ElementType; shape = "array"; return true; }
        if (t is INamedTypeSymbol n && n.IsGenericType && n.TypeArguments.Length == 1)
        {
            switch (n.ConstructedFrom.ToDisplayString())
            {
                case "System.ReadOnlySpan<T>": shape = "rospan"; break;
                case "System.Span<T>": shape = "span"; break;
                case "System.ReadOnlyMemory<T>": case "System.Memory<T>": shape = "array"; break;
                case "System.Collections.Generic.IReadOnlyList<T>": case "System.Collections.Generic.IEnumerable<T>":
                case "System.Collections.Generic.IReadOnlyCollection<T>": case "System.Collections.Generic.IList<T>":
                case "System.Collections.Generic.ICollection<T>": shape = "array"; break;
                case "System.Collections.Generic.List<T>": shape = "list"; break;
                case "System.Collections.Generic.ISet<T>": case "System.Collections.Generic.IReadOnlySet<T>":
                case "System.Collections.Generic.HashSet<T>": shape = "set"; break;
                default: return false;
            }
            element = n.TypeArguments[0];
            return true;
        }
        return false;
    }

    private string Boundaries(ITypeSymbol type) => string.Concat(
        StructContract.Create(_structs[type].Name, (INamedTypeSymbol)type, true, this, _ => { })
            .Fields.Select(field => ", " + (field.Offset + field.Size)));

    public string TryParameter(IParameterSymbol p, out Marshalled m)
    {
        m = null;
        if (p.RefKind == RefKind.In && _structs.TryGetValue(p.Type, out var st))
        {
            Dependencies.Add(st.Name);
            var n0 = Identifier(p.Name);
            m = new Marshalled { Argument = "v_" + n0 };
            m.Parameters.Add(new NativeParameter { CType = "const " + st.Name + "*", CsType = Cs(p.Type) + "*", Name = n0 });
            // Sized structs start with their own size, so old callers keep working when fields are appended.
            m.Before = st.Sized
                ? "var v_" + n0 + " = global::Rowles.NativeABI.Runtime.NativeMarshal.ReadSized<" + Cs(p.Type) + ">(" + n0 + Boundaries(p.Type) + ");"
                : "if (" + n0 + " == null) throw new global::System.ArgumentNullException(\"" + n0 + "\"); var v_" + n0 + " = *" + n0 + ";";
            return null;
        }
        var name = Snake(p.Name);
        if (IsKeyword(name)) name += "_";
        if ((p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out) && TryPlain(p.Type, out var c, out var cs)
            && p.Type.SpecialType != SpecialType.System_IntPtr)
        {
            bool input = p.RefKind == RefKind.Ref;
            if (p.GetAttributes().Any(a => a.AttributeClass?.Name == "NativeProgressAttribute"))
            {
                if (p.Type.TypeKind == TypeKind.Enum) return "enum progress";
                if (input) return "progress must be an out parameter";
                m = new Marshalled
                {
                    First = $"if ({name} == null) throw new global::System.ArgumentNullException(nameof({name})); *{name} = default; {Cs(p.Type)} v_{name} = default;",
                    Argument = "out v_" + name,
                    Always = "*" + name + " = " + FromManaged(p.Type, "v_" + name) + "; "
                };
                m.Parameters.Add(new NativeParameter { CType = c + "*", CsType = cs + "*", Name = name });
                return null;
            }
            var local = "v_" + name;
            m = new Marshalled
            {
                Before = $"if ({name} == null) throw new global::System.ArgumentNullException(nameof({name})); "
                    + Cs(p.Type) + " " + local + (input ? " = " + ToManaged(p.Type, "(*" + name + ")") : "") + ";",
                Argument = (input ? "ref " : "out ") + local,
                Prepare = "var converted_" + name + " = " + FromManaged(p.Type, local) + "; ",
                After = "*" + name + " = converted_" + name + "; "
            };
            m.Parameters.Add(new NativeParameter { CType = c + "*", CsType = cs + "*", Name = name });
            return null;
        }
        if (p.RefKind == RefKind.None && p.Type is INamedTypeSymbol { DelegateInvokeMethod: { } invoke }
            && p.GetAttributes().Any(a => a.AttributeClass?.Name == "NativeSynchronousAttribute"))
        {
            var native = new List<string> { "nint" };
            var cTypes = new List<string> { "void*" };
            var arguments = new List<string>();
            var values = new List<string> { name + "_context" };
            foreach (var item in invoke.Parameters)
            {
                if (item.RefKind != RefKind.None || !TryPlain(item.Type, out c, out cs)) return "callback parameter";
                native.Add(cs);
                cTypes.Add(c);
                var local = "callback_" + arguments.Count;
                arguments.Add(local);
                values.Add(FromManaged(item.Type, local));
            }
            c = cs = "void";
            if (invoke.RefKind != RefKind.None || !invoke.ReturnsVoid && !TryPlain(invoke.ReturnType, out c, out cs))
                return "callback result";
            native.Add(cs);
            var call = name + "(" + string.Join(", ", values) + ")";
            m = new Marshalled
            {
                Before = $"if ({name} == null) throw new global::System.ArgumentNullException(nameof({name}));",
                Argument = "(" + string.Join(", ", arguments) + ") => " + ToManaged(invoke.ReturnType, call)
            };
            m.Parameters.Add(new NativeParameter { CType = c + " (*$)(" + string.Join(", ", cTypes) + ")", CsType = "delegate* unmanaged[Cdecl]<" + string.Join(", ", native) + ">", Name = name });
            m.Parameters.Add(new NativeParameter { CType = "void*", CsType = "nint", Name = name + "_context" });
            return null;
        }
        if (p.RefKind != RefKind.None) return "passed by reference";
        return TryParameter(p.Type, p.Name, p.NullableAnnotation == NullableAnnotation.Annotated, out m);
    }

    public string TryParameter(ITypeSymbol t, string rawName, bool nullable, out Marshalled m)
    {
        var name = Snake(rawName);
        if (name.Length == 0) name = "unused";
        if (IsKeyword(name)) name += "_";
        m = new Marshalled();
        if (TryPlain(t, out var c, out var cs))
        {
            m.Parameters.Add(new NativeParameter { CType = c, CsType = cs, Name = name });
            m.Argument = ToManaged(t, name);
            return null;
        }
        if (t.SpecialType == SpecialType.System_String)
        {
            m.Parameters.Add(new NativeParameter { CType = "const char*", CsType = "byte*", Name = name });
            m.Parameters.Add(new NativeParameter { CType = "size_t", CsType = "nuint", Name = name + "_len" });
            m.Argument = "global::Rowles.NativeABI.Runtime.NativeMarshal." + (nullable ? "OptionalString" : "String") + "(" + name + ", " + name + "_len, \"" + name + "\")";
            return null;
        }
        var display = t.ToDisplayString();
        if (display == "System.Guid")
        {
            Dependencies.Add(Prefix + "guid");
            m.Parameters.Add(new NativeParameter { CType = "const " + Prefix + "guid*", CsType = "global::Rowles.NativeABI.Runtime.NativeGuid*", Name = name });
            m.Argument = "global::Rowles.NativeABI.Runtime.NativeGuid.Read(" + name + ")";
            return null;
        }
        if (display == "System.TimeSpan")
        {
            m.Parameters.Add(new NativeParameter { CType = "int64_t", CsType = "long", Name = name + "_us" });
            m.Argument = "global::System.TimeSpan.FromTicks(checked(" + name + "_us * 10L))";
            return null;
        }
        if (display == "System.Threading.CancellationToken")
        {
            m.Parameters.Add(new NativeParameter { CType = Prefix + "cancel*", CsType = "nint", Name = name });
            m.Argument = "global::Rowles.NativeABI.Runtime.NativeMarshal.Token(" + name + ")";
            UseHandle(Prefix + "cancel");
            return null;
        }
        if (t is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            var inner = nt.TypeArguments[0];
            if (inner.ToDisplayString() == "System.TimeSpan")
            {
                m.Parameters.Add(new NativeParameter { CType = "const int64_t*", CsType = "long*", Name = name + "_us" });
                m.Argument = "(" + name + "_us == null ? null : global::System.TimeSpan.FromTicks(checked(*" + name + "_us * 10L)))";
                return null;
            }
            if (!TryPlain(inner, out c, out cs)) return "optional " + inner.ToDisplayString();
            m.Parameters.Add(new NativeParameter { CType = "const " + c + "*", CsType = cs + "*", Name = name });
            m.Argument = "(" + name + " == null ? default(" + Cs(inner) + "?) : " + ToManaged(inner, "(*" + name + ")") + ")";
            return null;
        }
        if (!_handles.ContainsKey(t) && TryElement(t, out var element, out var shape))
        {
            string elementCs, elementC, helper;
            if (_structs.TryGetValue(element, out var es)) { if (es.Sized) return "array of a sized struct, which could never grow"; Dependencies.Add(es.Name); elementC = es.Name; elementCs = Cs(element); helper = "Values"; }
            else if (element.TypeKind == TypeKind.Enum && TryPlain(element, out elementC, out elementCs)) helper = "Enums";
            else if (TryPlain(element, out elementC, out elementCs) && element.SpecialType != SpecialType.System_Boolean && element.SpecialType != SpecialType.System_Char) { elementCs = Cs(element); helper = "Values"; }
            else if (element.SpecialType == SpecialType.System_String) { elementC = Prefix + "str"; Dependencies.Add(elementC); elementCs = "global::Rowles.NativeABI.Runtime.NativeString"; helper = "Strings"; }
            else if (TryHandle(element, out elementC)) { elementC += "* const"; elementCs = "nint"; helper = "Handles"; }
            else return "collection of " + element.ToDisplayString();
            bool writable = shape == "span";
            m.Parameters.Add(new NativeParameter { CType = (writable || helper == "Handles" ? "" : "const ") + elementC + "*", CsType = elementCs + "*", Name = name });
            m.Parameters.Add(new NativeParameter { CType = "size_t", CsType = "nuint", Name = name + "_count" });
            var arguments = "(" + name + ", " + name + "_count, \"" + name + "\")";
            if (helper == "Values" && (shape == "span" || shape == "rospan"))
                m.Argument = "global::Rowles.NativeABI.Runtime.NativeMarshal.Span<" + Cs(element) + ">" + arguments;
            else if (writable) return "writable span of " + element.ToDisplayString();
            else
            {
                var array = "global::Rowles.NativeABI.Runtime.NativeMarshal." + helper + (helper == "Strings" ? "" : "<" + Cs(element) + ">") + arguments;
                if (helper == "Enums")
                    array = "global::System.Array.ConvertAll(global::Rowles.NativeABI.Runtime.NativeMarshal.Values<" + elementCs + ">" + arguments + ", static item_ => " + ToManaged(element, "item_") + ")";
                m.Argument = shape == "list" ? "new global::System.Collections.Generic.List<" + Cs(element) + ">(" + array + ")"
                    : shape == "set" ? "new global::System.Collections.Generic.HashSet<" + Cs(element) + ">(" + array + ")" : array;
                if (nullable) m.Argument = "(" + name + " == null && " + name + "_count == 0 ? null : " + m.Argument + ")";
            }
            return null;
        }
        if (TryHandle(t, out c))
        {
            m.Parameters.Add(new NativeParameter { CType = c + "*", CsType = "nint", Name = name });
            m.Argument = "global::Rowles.NativeABI.Runtime.NativeHandles." + (nullable && t.IsReferenceType ? "GetOptional" : "Get") + "<" + Cs(t) + ">(" + name + ", \"" + name + "\")";
            return null;
        }
        return Unsupported(t);
    }

    public string TryReturn(ITypeSymbol t, bool owns, ICollection<string> taken, out MarshalledReturn r)
    {
        string Free(string name) => taken.Contains(name) ? "result_" + name : name;
        r = new MarshalledReturn();
        if (t.SpecialType == SpecialType.System_Void) return null;
        if (t.IsTupleType && t is INamedTypeSymbol tuple)
        {
            // Each part of a tuple becomes a result of its own, under its own name.
            foreach (var part in tuple.TupleElements)
            {
                var reason = TryOut(part.Type, owns, Free(Identifier(part.Name)), "returned_.@" + part.Name, r);
                if (reason != null) return "tuple with " + reason;
            }
            return null;
        }
        return TryOut(t, owns, taken.Contains("result") ? "result_value" : "result", "returned_", r);
    }

    private string TryOut(ITypeSymbol t, bool owns, string name, string value, MarshalledReturn made)
    {
        void Out(string cType, string csType, string n, string store)
        {
            if (cType == Prefix + "buffer") Dependencies.Add(cType);
            made.Parameters.Add(new NativeParameter { CType = cType + "*", CsType = csType + "*", Name = n });
            made.Check += "if (" + n + " == null) throw new global::System.ArgumentNullException(\"" + n + "\"); ";
            var staged = "staged_" + n;
            made.Declare += csType + " " + staged + " = default; ";
            made.Prepare += staged + " = " + store + "; ";
            made.Store += "*" + n + " = " + staged + "; ";
            if (csType == "global::Rowles.NativeABI.Runtime.NativeBuffer")
                made.Cleanup += "global::Rowles.NativeABI.Runtime.NativeCommon.FreeBuffer(" + staged + "); ";
            else if (csType == "nint" && cType.EndsWith("*", StringComparison.Ordinal) && cType != "void*")
                made.Cleanup += "global::Rowles.NativeABI.Runtime.NativeHandles.Rollback(" + staged + "); ";
        }
        if (TryPlain(t, out var c, out var cs)) { Out(c, cs, name, FromManaged(t, value)); return null; }
        if (_structs.TryGetValue(t, out var st))
        {
            Dependencies.Add(st.Name);
            if (!st.Sized) { Out(st.Name, Cs(t), name, value); return null; }
            made.Parameters.Add(new NativeParameter { CType = st.Name + "*", CsType = Cs(t) + "*", Name = name });
            made.Check += "global::Rowles.NativeABI.Runtime.NativeMarshal.CheckSized(" + name + ", \"" + name + "\"" + Boundaries(t) + "); ";
            made.Store += "global::Rowles.NativeABI.Runtime.NativeMarshal.WriteSized(" + name + ", " + value + "); ";
            return null;
        }
        if (t.SpecialType == SpecialType.System_String || t is IArrayTypeSymbol bytes && bytes.ElementType.SpecialType == SpecialType.System_Byte)
        {
            Out(Prefix + "buffer", "global::Rowles.NativeABI.Runtime.NativeBuffer", name, "global::Rowles.NativeABI.Runtime.NativeBuffer.From(" + value + ")");
            return null;
        }
        if (t.ToDisplayString() == "System.Guid")
        {
            Dependencies.Add(Prefix + "guid");
            Out(Prefix + "guid", "global::Rowles.NativeABI.Runtime.NativeGuid", name, "global::Rowles.NativeABI.Runtime.NativeGuid.From(" + value + ")");
            return null;
        }
        if (t.ToDisplayString() == "System.TimeSpan") { Out("int64_t", "long", name + "_us", value + ".Ticks / 10"); return null; }
        if (t is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            if (!TryPlain(nt.TypeArguments[0], out c, out cs)) return "optional " + nt.TypeArguments[0].ToDisplayString();
            Out(c, cs, name, value + ".HasValue ? " + FromManaged(nt.TypeArguments[0], value + ".Value") + " : default");
            Out("bool", "byte", "has_" + name, "(byte)(" + value + ".HasValue ? 1 : 0)");
            return null;
        }
        if (!_handles.ContainsKey(t) && TryElement(t, out var element, out var shape))
        {
            if (shape == "span" || shape == "rospan" || t is INamedTypeSymbol mem && mem.Name.EndsWith("Memory", StringComparison.Ordinal))
            {
                if (!TryPlain(element, out var bufferType, out _) || element.TypeKind == TypeKind.Enum || element.SpecialType == SpecialType.System_IntPtr)
                    return "unsupported buffer element";
                made.Elements.Add(name + " bytes of " + bufferType);
                var span = value + (shape == "array" ? ".Span" : "");
                Out(Prefix + "buffer", "global::Rowles.NativeABI.Runtime.NativeBuffer", name,
                    "global::Rowles.NativeABI.Runtime.NativeBuffer.From(global::System.Runtime.InteropServices.MemoryMarshal.AsBytes(" + span + "))");
                return null;
            }
            if (element.TypeKind == TypeKind.Enum && t is IArrayTypeSymbol && TryPlain(element, out _, out _))
                value = "(" + value + " == null ? null : global::System.Array.ConvertAll(" + value + ", static item_ => " + FromManaged(element, "item_") + "))";
            else if (element.TypeKind == TypeKind.Enum || element.SpecialType == SpecialType.System_IntPtr || !(TryPlain(element, out _, out _) || element.SpecialType == SpecialType.System_String || TryHandle(element, out _)))
                return "collection of " + element.ToDisplayString();
            if (TryPlain(element, out var itemType, out _)) made.Elements.Add(name + " list of " + itemType);
            Out(Prefix + "list*", "nint", name, "global::Rowles.NativeABI.Runtime.NativeHandles.AddList(" + value + ")");
            UseHandle(Prefix + "list");
            return null;
        }
        if (TryHandle(t, out c))
        {
            made.Handle = true;
            if (owns)
            {
                made.Declare += "bool attempted_" + name + " = false; ";
                made.Prepare += "attempted_" + name + " = true; ";
                made.Cleanup += "if (!attempted_" + name + ") global::Rowles.NativeABI.Runtime.NativeHandles.Discard(" + value + "); ";
            }
            Out(c + "*", "nint", name, "global::Rowles.NativeABI.Runtime.NativeHandles.Add(" + value + ", " + (owns ? "true" : "false") + ")");
            return null;
        }
        return Unsupported(t);
    }

    private static string Unsupported(ITypeSymbol t)
    {
        var d = t.ToDisplayString();
        if (t.TypeKind == TypeKind.TypeParameter) return "generic";
        if (t.TypeKind == TypeKind.Delegate) return "callback";
        if (d.StartsWith("System.Threading.Tasks.", StringComparison.Ordinal) || d.StartsWith("System.Collections.Generic.IAsync", StringComparison.Ordinal)) return "async";
        if (d.StartsWith("System.Collections.", StringComparison.Ordinal)) return "dictionary or other collection";
        if (d.StartsWith("(", StringComparison.Ordinal)) return "tuple";
        if (t.IsRefLikeType) return "ref struct or span";
        if (t is INamedTypeSymbol n && n.IsGenericType) return "generic";
        return "type outside the ABI: " + d;
    }

    public static bool Valid(string name) => !string.IsNullOrEmpty(name) && !IsKeyword(name)
        && IsLetter(name[0]) && name.All(c => IsLetter(c) || c is >= '0' and <= '9' or '_');

    private static bool IsLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    public static string Identifier(string raw)
    {
        var name = Snake(raw);
        return IsKeyword(name) ? name + "_" : name;
    }

    private static bool IsKeyword(string n) => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(n) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None || Array.IndexOf(new[] { "delete", "friend", "virtual", "alignas", "alignof", "and", "and_eq", "asm", "bitand", "bitor", "catch", "char16_t", "char32_t", "compl", "const_cast", "constexpr", "decltype", "dynamic_cast", "export", "mutable", "noexcept", "not", "not_eq", "nullptr", "or", "or_eq", "protected", "reinterpret_cast", "static_assert", "static_cast", "thread_local", "throw", "try", "typeid", "typename", "using", "wchar_t", "xor", "xor_eq", "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern", "float", "for", "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed", "sizeof", "static", "struct", "switch", "typedef", "union", "unsigned", "void", "volatile", "while", "result", "error", "self", "checked", "ref", "out", "in", "is", "as", "params", "object", "string", "operator", "event", "lock", "base", "this", "null", "namespace", "new", "class", "bool", "true", "false", "template", "internal", "private", "public", "explicit", "implicit", "fixed", "byte" }, n) >= 0;
}

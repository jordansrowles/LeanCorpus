using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Rowles.NativeABI.Generator.Model;

namespace Rowles.NativeABI.Generator;

internal static class ExportWriter
{
    private static bool HasRequired(INamedTypeSymbol t) => t != null && (t.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } || m is IFieldSymbol { IsRequired: true }) || HasRequired(t.BaseType));

    internal static string Project(TypeMapper mapper, INamedTypeSymbol type, string prefix, ISymbol member, IMethodSymbol accessor, string symbol, string identity, List<Export> exports)
    {
        var declaring = TypeMapper.Cs(accessor.ContainingType);
        var target = accessor.IsStatic ? declaring : "((" + declaring + ")self_)";
        var self = accessor.IsStatic || accessor.MethodKind == MethodKind.Constructor ? null : type;
        if (accessor.IsGenericMethod) return "generic";
        if (member is IPropertySymbol p)
        {
            if (accessor.MethodKind == MethodKind.PropertyGet)
                return Build(mapper, accessor, self, symbol, identity, target + ".@" + p.Name, owns: false, "projected", exports, member);
            return Build(mapper, accessor, self, symbol, identity, target + ".@" + p.Name + " = {0}", owns: true, "projected", exports, member);
        }
        if (accessor.MethodKind == MethodKind.Constructor && HasRequired(type) && !accessor.GetAttributes().Any(a => a.AttributeClass?.Name == "SetsRequiredMembersAttribute")) return "required members";
        if (accessor.MethodKind == MethodKind.Constructor)
            return Build(mapper, accessor, null, symbol, identity, "new " + TypeMapper.Cs(type) + "({0})", owns: true, "projected", exports, member, type);
        return Build(mapper, accessor, self, symbol, identity, target + ".@" + accessor.Name + "({0})", owns: true, "projected", exports, member);
    }

    internal static string Build(TypeMapper mapper, IMethodSymbol method, INamedTypeSymbol self, string symbol, string identity, string call, bool owns, string origin, List<Export> exports, ISymbol documented = null, ITypeSymbol returns = null)
    {
        if (!TypeMapper.Valid(symbol)) return "invalid C symbol";
        mapper.Dependencies.Clear();
        var native = new List<NativeParameter>();
        var before = new StringBuilder();
        if (self != null)
        {
            var reason = mapper.TryParameter(self, "handle", false, out var s);
            if (reason != null) return reason;
            s.Parameters[0].Name = "self";
            native.AddRange(s.Parameters);
            before.Append("        var self_ = global::Rowles.NativeABI.Runtime.NativeHandles.Get<" + TypeMapper.Cs(self) + ">(self, \"self\");\n");
        }
        var prepare = new StringBuilder();
        var after = new StringBuilder();
        var first = "";
        var always = "";
        var arguments = new List<string>();
        bool Receiver(IParameterSymbol p) => origin == "written" && identity.StartsWith("global::", StringComparison.Ordinal)
            && p.Ordinal == 0 && p.Name == "self" && p.RefKind == RefKind.None && mapper.IsHandle(p.Type)
            && p.NullableAnnotation != NullableAnnotation.Annotated;
        foreach (var p in method.Parameters)
        {
            var reason = mapper.TryParameter(p, out var m);
            if (reason == null && Receiver(p))
            {
                m.Parameters[0].Name = "self";
                m.Argument = "global::Rowles.NativeABI.Runtime.NativeHandles.Get<" + TypeMapper.Cs(p.Type) + ">(self, nameof(self))";
            }
            if (reason != null) return reason;
            native.AddRange(m.Parameters);
            if (m.Before.Length > 0) before.Append("        " + m.Before + "\n");
            prepare.Append(m.Prepare);
            after.Append(m.After);
            first += m.First.Length == 0 ? "" : "        " + m.First + "\n";
            always += m.Always;
            arguments.Add(p.RefKind == RefKind.None ? "(" + TypeMapper.Cs(p.Type) + ")(" + m.Argument + ")" : p.RefKind == RefKind.In ? "in " + m.Argument : m.Argument);
        }
        mapper.Contracts.TryGetValue(symbol, out var contract);
        if (contract.Owns.HasValue) owns = contract.Owns.Value;
        var why = mapper.TryReturn(returns ?? method.ReturnType, owns, new HashSet<string>(native.Select(n => n.Name)), out var r);
        if (why != null) return why;
        // Only ask where the answer matters. If the type becomes disposable later, this fails until someone decides.
        bool undecided = r.Handle && method.MethodKind != MethodKind.Constructor && !contract.Owns.HasValue;
        if (undecided && Handles(returns ?? method.ReturnType).Any(t => mapper.IsHandle(t) && mapper.CanDispose(t))) return "declare handle ownership";
        bool disposableItems = method.MethodKind != MethodKind.Constructor && Handles(returns ?? method.ReturnType).Any(mapper.IsListOfDisposables);
        if (disposableItems && !contract.Owns.HasValue) return "declare who owns the disposable items of the list";
        if (disposableItems && owns) return "a list cannot own its disposable items";
        if (contract.Owns.HasValue && (!r.Handle && !disposableItems || method.MethodKind == MethodKind.Constructor))
            return "ownership applies only to non-constructor handle results";
        var terms = new List<string>();
        if (r.Handle && !undecided) terms.Add(owns ? "owned" : "borrowed");
        if (disposableItems) terms.Add("borrowed items");
        if (contract.Meaning != null) terms.Add("meaning=" + SymbolDisplay.FormatLiteral(contract.Meaning, true));
        foreach (var p in method.Parameters)
        {
            if (p.Type.IsReferenceType && !Receiver(p)) terms.Add(p.Name + (p.NullableAnnotation == NullableAnnotation.Annotated ? "=optional" : "=required"));
            if (p.HasExplicitDefaultValue)
                terms.Add(p.Name + "=" + (p.ExplicitDefaultValue == null ? "default" : SymbolDisplay.FormatPrimitive(p.ExplicitDefaultValue, true, false)));
            if (p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out) terms.Add(p.Name + "=" + p.RefKind + (p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Rowles.NativeABI.Attributes.NativeProgressAttribute") ? ", stored on failure too" : ""));
            if (p.Type.TypeKind == TypeKind.Delegate) terms.Add(p.Name + "=synchronous");
        }
        if (method.ReturnType.IsReferenceType) terms.Add(method.ReturnNullableAnnotation == NullableAnnotation.Annotated ? "nullable result" : "required result");
        terms.AddRange(r.Elements);
        var detail = string.Join(", ", terms);
        var seen = new HashSet<string>();
        foreach (var parameter in native.Concat(r.Parameters))
            if (!seen.Add(parameter.Name)) return "parameter name clash";
        native.AddRange(r.Parameters);

        var csParameters = string.Join(", ", native.Select(n => n.CsType + " " + n.Name));
        var forward = string.Join(", ", native.Select(n => n.Name));
        var expression = string.Format(call.Replace("{0}", "\u0001"), new object[0]).Replace("\u0001", string.Join(", ", arguments));
        var isVoid = r.Parameters.Count == 0;
        // Handles read by the body are held until it returns, so freeing one on another thread cannot dispose it mid-call.
        var holds = native.Any(n => n.CsType == "nint" || n.CsType == "nint*");
        var commit = r.Prepare + prepare + r.Store + after;
        if (r.Cleanup.Length > 0)
            commit = "try { " + commit + "} catch { " + r.Cleanup + "throw; }";
        var work = "        " + (isVoid ? "" : "var returned_ = ") + expression + ";\n        " + r.Declare + commit + "\n";
        if (always.Length > 0) work = "        try\n        {\n" + work + "        }\n        finally { " + always + "}\n";
        // The export frame holds no buffers and never inlines the body: dotnet/runtime #136201 aborts the
        // process when the first call into the library lands in a frame with a stack cookie.
        var cs = "    [global::System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"" + symbol + "\", CallConvs = [typeof(global::System.Runtime.CompilerServices.CallConvCdecl)])]\n"
            + "    public static int " + symbol + "(" + csParameters + (native.Count > 0 ? ", " : "") + "nint* error)\n    {\n"
            + "        if (error != null) *error = 0;\n        try { if (global::Rowles.NativeABI.Runtime.NativeProcess.Forked) return 14; } catch (global::System.Exception) { return 99; }\n        " + (holds ? "int mark = global::Rowles.NativeABI.Runtime.NativeHandles.Mark();\n        " : "") + "try { body_" + symbol + "(" + forward + "); return 0; }\n"
            + "        catch (global::System.Exception exception) { return global::Rowles.NativeABI.Runtime.NativeErrors.Capture(exception, error); }\n" + (holds ? "        finally { global::Rowles.NativeABI.Runtime.NativeHandles.Unpin(mark); }\n" : "") + "    }\n"
            + "    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]\n"
            + "    private static void body_" + symbol + "(" + csParameters + ")\n    {\n"
            + first + (r.Check.Length > 0 ? "        " + r.Check + "\n" : "") + before + work + "    }\n";
        var signature = "int32_t " + symbol + "(" + string.Concat(native.Select(n => (n.CType.Contains("$") ? n.CType.Replace("$", n.Name) : n.CType + " " + n.Name) + ", ")) + mapper.Prefix + "error** error)";
        exports.Add(new Export { Symbol = symbol, Identity = identity, CSignature = signature + (detail.Length == 0 ? "" : " | " + detail),
            Target = ManifestBuilder.Target(method), Kind = origin == "written" ? ManifestBuilder.Kind(method) : "projection",
            Dependencies = mapper.Dependencies.ToArray(), CsCode = cs, Origin = origin, Header = HeaderWriter.Summary(documented ?? method)
            + (detail.Length == 0 ? "" : "/* " + detail.Replace("*/", "* /") + " */\n") + (mapper.Prefix + "api ").ToUpperInvariant() + signature + ";\n" });
        return null;
    }

    private static IEnumerable<ITypeSymbol> Handles(ITypeSymbol t) => t is INamedTypeSymbol { IsTupleType: true } tuple ? tuple.TupleElements.Select(e => e.Type) : new[] { t };
}

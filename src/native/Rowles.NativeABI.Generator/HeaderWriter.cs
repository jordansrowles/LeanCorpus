using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Rowles.NativeABI.Generator.Model;

namespace Rowles.NativeABI.Generator;

internal static class HeaderWriter
{
    internal static string Summary(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrEmpty(xml)) return "";
        try
        {
            var root = XElement.Parse(xml.StartsWith("<member", StringComparison.Ordinal) || xml.StartsWith("<doc", StringComparison.Ordinal) ? xml : "<doc>" + xml + "</doc>");
            var summary = root.Element("summary");
            if (summary == null) return "";
            foreach (var see in summary.Descendants().Where(e => e.Name == "see" || e.Name == "paramref").ToList())
                see.ReplaceWith((see.Attribute("cref")?.Value.Split('(')[0].Split('.', ':').Last()) ?? see.Attribute("name")?.Value ?? see.Attribute("langword")?.Value ?? "");
            var text = Regex.Replace(summary.Value, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim().Replace("*/", "* /");
            return text.Length == 0 ? "" : "/** " + text + " */\n";
        }
        catch (System.Xml.XmlException) { return ""; }
    }

    internal static string Write(string library, TypeMapper mapper, List<StructContract> structs, List<EnumContract> enums, List<Export> exports)
    {
        var up = library.ToUpperInvariant();
        var h = new StringBuilder(("/* Generated from the managed API. Do not edit. */\n#ifndef ~NATIVE_H\n#define ~NATIVE_H\n\n#include <stdbool.h>\n#include <stddef.h>\n#include <stdint.h>\n\n#if UINTPTR_MAX != UINT64_MAX\n#error \"This library needs a 64-bit platform.\"\n#endif\n\n#if defined(_WIN32)\n#define ~API __declspec(dllimport)\n#else\n#define ~API\n#endif\n#ifdef __cplusplus\n#define ~ASSERT static_assert\nextern \"C\" {\n#else\n#define ~ASSERT _Static_assert\n#endif\n\n/** Pass as a string length when the text ends with a zero byte. */\n#define ~NTS SIZE_MAX\n\n").Replace("~", up + "_"));
        foreach (var name in mapper.UsedHandles.Concat(new[] { mapper.Prefix + "error", mapper.Prefix + "object" }).Distinct().OrderBy(n => n, StringComparer.Ordinal)) h.Append("typedef struct " + name + " " + name + ";\n");
        h.Append("\n");
        foreach (var e in enums) h.Append(Summary(e.Type)).Append(e.Header());
        foreach (var x in structs) h.Append(x.Header(up + "_ASSERT", Summary(x.Type)));
        foreach (var e in exports.OrderBy(e => e.Origin == "written" ? 0 : 1).ThenBy(e => e.Symbol, StringComparer.Ordinal)) h.Append(e.Header).Append('\n');
        h.Append("#ifdef __cplusplus\n}\n#endif\n#endif\n");
        return h.ToString();
    }
}

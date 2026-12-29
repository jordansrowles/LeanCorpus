using Microsoft.CodeAnalysis;

namespace Rowles.NativeABI.Tests;

internal sealed record GeneratedLibrary(string Header, string Lock, string Source, Diagnostic[] Diagnostics, Compilation Compilation);

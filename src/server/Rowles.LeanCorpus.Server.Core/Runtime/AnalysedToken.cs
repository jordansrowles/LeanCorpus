namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>One token an analyser produced, with its position and character offsets.</summary>
internal readonly record struct AnalysedToken(string Term, int Position, int StartOffset, int EndOffset, string Type, int PositionLength);

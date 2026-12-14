using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;

internal enum CodecOutcomeKind { Decoded, Format, Integrity, Resource, Validation, File, Unexpected }

/// <summary>
/// Classifies a decode result by the real CodecKit exception hierarchy and its error code.
/// Anything outside the four <see cref="CodecException"/> families and <see cref="CodecFileException"/>
/// is unexpected, including <see cref="UserCodeException"/> for built-in codecs.
/// </summary>
internal readonly record struct CodecOutcome(CodecOutcomeKind Kind, string Code, string Type)
{
    internal static readonly CodecOutcome Decoded = new(CodecOutcomeKind.Decoded, "", "");

    internal bool IsStructured => Kind is not CodecOutcomeKind.Decoded and not CodecOutcomeKind.Unexpected;

    internal static CodecOutcome Classify(Exception error) => error switch
    {
        CodecFormatException format => Create(CodecOutcomeKind.Format, format.ErrorCode, error),
        CodecIntegrityException integrity => Create(CodecOutcomeKind.Integrity, integrity.ErrorCode, error),
        CodecResourceException resource => Create(CodecOutcomeKind.Resource, resource.ErrorCode, error),
        CodecValidationException validation => Create(CodecOutcomeKind.Validation, validation.ErrorCode, error),
        CodecFileException file when Enum.IsDefined(file.ErrorCode) =>
            new(CodecOutcomeKind.File, file.ErrorCode.ToString(), error.GetType().Name),
        _ => new(CodecOutcomeKind.Unexpected, "", error.GetType().FullName ?? error.GetType().Name)
    };

    private static CodecOutcome Create(CodecOutcomeKind kind, CodecErrorCode code, Exception error) =>
        Enum.IsDefined(code)
            ? new(kind, code.ToString(), error.GetType().Name)
            : new(CodecOutcomeKind.Unexpected, code.ToString(), error.GetType().Name);

    public override string ToString() => Kind == CodecOutcomeKind.Decoded ? "Decoded" : $"{Kind}/{Code} ({Type})";
}

using Microsoft.CodeAnalysis;

namespace Rowles.LeanCorpus.SourceGen.Models;

/// <summary>
/// The kind of LeanCorpus field a property maps to.
/// </summary>
internal enum FieldKind
{
    Text,
    String,
    Numeric,
    Vector,
    GeoPoint,
    StoredString,
    StoredBinary,
}

/// <summary>
/// The CLR shape of the property value, used by emitters to pick the right projection.
/// </summary>
internal enum ValueShape
{
    SingleValue,
    StringList,
    StringArray,
    FloatArray,
    ByteArray,
}

/// <summary>
/// The CLR primitive category for numeric-mapped properties.
/// </summary>
internal enum NumericKind
{
    None,
    Integral,
    FloatingPoint,
    Decimal,
    DateTimeOffset,
    DateOnly,
    TimeOnly,
}

internal sealed record FieldModel(
    string PropertyName,
    string FieldName,
    string PropertyTypeFullName,
    FieldKind FieldKind,
    ValueShape ValueShape,
    NumericKind NumericKind,
    string NumericEncoding,
    int VectorDimension,
    bool IsStored,
    bool IsIndexed,
    bool IsRequired,
    bool IsNullable,
    bool CanAssignFromGeneratedCode,
    int Usage = 0);

internal sealed record DocumentModel(
    string TypeName,
    string FullyQualifiedTypeName,
    string Namespace,
    string DocumentName,
    bool StrictSchema,
    bool IsValueType,
    string Accessibility,
    EquatableList<FieldModel> Fields,
    bool CanGenerateFromStored,
    string? FromStoredBlockerProperty,
    bool HasNumericEncodingProperty);

/// <summary>
/// What was read from one type. The diagnostics stay apart from the model because their locations change with
/// every edit of the file.
/// </summary>
internal sealed record ReadResult(DocumentModel? Model, System.Collections.Generic.IReadOnlyList<Diagnostic> Diagnostics);

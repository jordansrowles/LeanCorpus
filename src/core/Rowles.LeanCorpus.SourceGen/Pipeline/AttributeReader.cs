using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Rowles.LeanCorpus.SourceGen.Diagnostics;
using Rowles.LeanCorpus.SourceGen.Models;

namespace Rowles.LeanCorpus.SourceGen.Pipeline;

internal static class AttributeReader
{
    public const string LeanDocumentAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanDocumentAttribute";
    public const string LeanIgnoreAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanIgnoreAttribute";
    public const string LeanTextAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanTextAttribute";
    public const string LeanStringAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanStringAttribute";
    public const string LeanNumericAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanNumericAttribute";
    public const string LeanVectorAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanVectorAttribute";
    public const string LeanGeoPointAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanGeoPointAttribute";
    public const string LeanStoredAttribute = "Rowles.LeanCorpus.Mapping.Attributes.LeanStoredAttribute";

    private const string LeanGeoLocationTypeName = "Rowles.LeanCorpus.Mapping.LeanGeoLocation";

    public static ReadResult Read(INamedTypeSymbol typeSymbol, AttributeData documentAttribute, Compilation compilation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (documentName, strictSchema) = ReadDocumentOptions(typeSymbol.Name, documentAttribute);
        var diagnostics = new List<Diagnostic>();

        string ns = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : typeSymbol.ContainingNamespace.ToDisplayString();
        string fqn = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string accessibility = typeSymbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            _ => "internal",
        };

        if (typeSymbol.ContainingType is not null || typeSymbol.TypeParameters.Length > 0 || typeSymbol.IsFileLocal)
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.UnsupportedDocumentTarget,
                typeSymbol.Locations.FirstOrDefault(),
                typeSymbol.ToDisplayString()));

            return new ReadResult(null, diagnostics);
        }

        var fields = new List<FieldModel>();
        var locations = new Dictionary<string, Location?>();

        foreach (var member in typeSymbol.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member is not IPropertySymbol property) continue;

            var fieldModel = ReadProperty(property, diagnostics);
            if (fieldModel != null)
            {
                fields.Add(fieldModel);
                locations[property.Name] = property.Locations.FirstOrDefault();
            }
        }

        RemoveDuplicateFields(typeSymbol, fields, locations, diagnostics);
        string? blocker = FindFromStoredBlocker(typeSymbol, fields, locations, diagnostics);

        // Engines before 4.4 have no such property.
        bool hasNumericEncoding = compilation.GetTypeByMetadataName("Rowles.LeanCorpus.Mapping.LeanField`2")
            ?.GetMembers("NumericEncoding").Length > 0;

        var model = new DocumentModel(
            TypeName: typeSymbol.Name,
            FullyQualifiedTypeName: fqn,
            Namespace: ns,
            DocumentName: documentName,
            StrictSchema: strictSchema,
            IsValueType: typeSymbol.IsValueType,
            Accessibility: accessibility,
            Fields: new EquatableList<FieldModel>(fields),
            CanGenerateFromStored: blocker is null,
            FromStoredBlockerProperty: blocker,
            HasNumericEncodingProperty: hasNumericEncoding);
        return new ReadResult(model, diagnostics);
    }

    private static (string Name, bool StrictSchema) ReadDocumentOptions(string defaultName, AttributeData documentAttribute)
    {
        string documentName = defaultName;
        bool strictSchema = true;
        foreach (var named in documentAttribute.NamedArguments)
        {
            switch (named.Key)
            {
                case "Name":
                    if (named.Value.Value is string n && !string.IsNullOrEmpty(n))
                        documentName = n;
                    break;
                case "StrictSchema":
                    if (named.Value.Value is bool s)
                        strictSchema = s;
                    break;
            }
        }

        return (documentName, strictSchema);
    }

    private static FieldModel? ReadProperty(IPropertySymbol property, List<Diagnostic> diagnostics)
    {
        if (HasAttribute(property, LeanIgnoreAttribute)) return null;

        var fieldAttrs = property.GetAttributes()
            .Where(a => IsLeanFieldAttribute(a))
            .ToImmutableArray();

        if (fieldAttrs.Length == 0) return null;

        if (property.IsStatic || property.IsIndexer || !CanReadFromGeneratedCode(property))
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.InaccessibleMappedMember,
                property.Locations.FirstOrDefault(),
                property.Name));
            return null;
        }

        if (fieldAttrs.Length > 1)
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.ConflictingAttributes,
                property.Locations.FirstOrDefault(),
                property.Name));
            return null;
        }

        return BuildFieldModel(property, fieldAttrs[0], diagnostics);
    }

    private static void RemoveDuplicateFields(INamedTypeSymbol typeSymbol, List<FieldModel> fields,
        Dictionary<string, Location?> locations, List<Diagnostic> diagnostics)
    {
        // Duplicate field names, counting the two numbers that a geo point is indexed as.
        var clashes = fields.GroupBy(f => f.FieldName)
            .Concat(fields.Where(f => f.FieldKind is FieldKind.Numeric or FieldKind.GeoPoint)
                .SelectMany(f => f.FieldKind == FieldKind.GeoPoint
                    ? new[] { (Name: f.FieldName + "_lat", Field: f), (Name: f.FieldName + "_lon", Field: f) }
                    : new[] { (Name: f.FieldName, Field: f) })
                .GroupBy(pair => pair.Name, pair => pair.Field))
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(field => (group.Key, Field: field)))
            .Distinct()
            .ToList();
        foreach (var (name, field) in clashes)
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.DuplicateFieldName, locations[field.PropertyName], name, typeSymbol.Name));
        fields.RemoveAll(field => clashes.Any(clash => clash.Field == field));
    }

    private static string? FindFromStoredBlocker(INamedTypeSymbol typeSymbol, List<FieldModel> fields,
        Dictionary<string, Location?> locations, List<Diagnostic> diagnostics)
    {
        foreach (var field in fields)
        {
            if (!CanRoundTrip(field))
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagnosticDescriptors.FromStoredNotEmitted,
                    typeSymbol.Locations.FirstOrDefault(),
                    typeSymbol.Name, field.PropertyName));
                return field.PropertyName;
            }
            if (!field.CanAssignFromGeneratedCode)
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagnosticDescriptors.FromStoredConstructionNotAvailable,
                    locations[field.PropertyName],
                    typeSymbol.Name, field.PropertyName));
                return field.PropertyName;
            }
        }

        if (!CanConstructFromStored(typeSymbol))
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.FromStoredConstructionNotAvailable,
                typeSymbol.Locations.FirstOrDefault(),
                typeSymbol.Name, typeSymbol.Name));
            return typeSymbol.Name;
        }

        if (!ConstructorSetsRequiredMembers(typeSymbol)
            && FindUnmappedRequiredMember(typeSymbol, fields) is { } required)
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.FromStoredConstructionNotAvailable,
                required.Locations.FirstOrDefault(location => location.IsInSource) ?? typeSymbol.Locations.FirstOrDefault(),
                typeSymbol.Name, required.Name));
            return required.Name;
        }

        return null;
    }

    /// <summary>Finds a required property or field that the generated object initialiser would leave out.</summary>
    private static ISymbol? FindUnmappedRequiredMember(INamedTypeSymbol typeSymbol, List<FieldModel> fields)
    {
        for (var type = typeSymbol; type is not null; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }
                    && !fields.Any(f => f.PropertyName == member.Name))
                    return member;
            }
        }

        return null;
    }

    private static bool ConstructorSetsRequiredMembers(INamedTypeSymbol typeSymbol)
        => typeSymbol.InstanceConstructors.Any(ctor => ctor.Parameters.Length == 0
            && HasAttribute(ctor, "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"));

    private static bool IsLeanFieldAttribute(AttributeData a)
    {
        var name = a.AttributeClass?.ToDisplayString();
        return name is LeanTextAttribute or LeanStringAttribute or LeanNumericAttribute
            or LeanVectorAttribute or LeanGeoPointAttribute or LeanStoredAttribute;
    }

    private static bool HasAttribute(ISymbol symbol, string fullName)
    {
        foreach (var a in symbol.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == fullName) return true;
        }
        return false;
    }

    private static bool CanReadFromGeneratedCode(IPropertySymbol property)
        => property.GetMethod is { } getter && IsAccessibleFromGeneratedCode(getter.DeclaredAccessibility);

    private static bool CanAssignFromGeneratedCode(IPropertySymbol property)
        => property.SetMethod is { } setter && IsAccessibleFromGeneratedCode(setter.DeclaredAccessibility);

    private static bool IsAccessibleFromGeneratedCode(Accessibility accessibility)
        => accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

    private static bool CanConstructFromStored(INamedTypeSymbol typeSymbol)
    {
        if (typeSymbol.IsValueType) return true;
        if (typeSymbol.IsAbstract) return false;

        foreach (var ctor in typeSymbol.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 0 && IsAccessibleFromGeneratedCode(ctor.DeclaredAccessibility))
                return true;
        }

        return false;
    }

    private static FieldModel? BuildFieldModel(IPropertySymbol property, AttributeData attr, List<Diagnostic> diagnostics)
    {
        string attrName = attr.AttributeClass!.ToDisplayString();
        string? fieldName = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null;
        if (string.IsNullOrEmpty(fieldName) || ContainsInvalidNameChar(fieldName!))
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.InvalidFieldName,
                property.Locations.FirstOrDefault(),
                fieldName ?? "<null>", property.Name));
            return null;
        }

        bool isRequired = ReadOption(attr, "Required", IsRequiredByDefault(property));
        bool stored = ReadOption(attr, "Stored", true);
        int usage = ReadOption(attr, "Usage", 0);
        bool isNullable = property.Type.NullableAnnotation == NullableAnnotation.Annotated || IsNullableValueType(property.Type);
        var underlying = UnwrapNullable(property.Type);

        string propTypeFqn = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var loc = property.Locations.FirstOrDefault();
        bool canAssign = CanAssignFromGeneratedCode(property);

        switch (attrName)
        {
            case LeanTextAttribute:
            case LeanStringAttribute:
            {
                bool isText = attrName == LeanTextAttribute;
                var (shape, ok) = ResolveStringShape(underlying);
                if (!ok)
                {
                    if (shape == ValueShape.SingleValue)
                        diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnsupportedPropertyType, loc, property.Name, propTypeFqn));
                    else
                        diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnsupportedCollectionShape, loc, property.Name, propTypeFqn));
                    return null;
                }
                return new FieldModel(property.Name, fieldName!, propTypeFqn,
                    isText ? FieldKind.Text : FieldKind.String,
                    shape, NumericKind.None, "None", 0, stored, true, isRequired, isNullable, canAssign, usage);
            }
            case LeanNumericAttribute:
            {
                string encoding = EncodingToString(ReadOption(attr, "Encoding", 0));
                var numericKind = ClassifyNumeric(underlying);
                if (numericKind == NumericKind.None)
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnsupportedPropertyType, loc, property.Name, propTypeFqn));
                    return null;
                }

                if (numericKind is NumericKind.DateTimeOffset or NumericKind.DateOnly or NumericKind.TimeOnly or NumericKind.Decimal
                    && encoding == "None")
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.MissingNumericEncoding, loc, property.Name, propTypeFqn));
                    return null;
                }

                if (numericKind == NumericKind.Decimal && encoding != "DecimalAsString")
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.InvalidNumericEncoding, loc, property.Name, propTypeFqn, encoding));
                    return null;
                }

                // decimal-as-string flips to stored
                FieldKind fk = (numericKind == NumericKind.Decimal && encoding == "DecimalAsString")
                    ? FieldKind.StoredString
                    : FieldKind.Numeric;

                if (fk == FieldKind.StoredString && !stored)
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.InvalidDecimalStringStorage, loc, property.Name));
                    return null;
                }

                // A decimal kept as a string is only stored, so the index cannot sort or facet on it.
                if (fk == FieldKind.StoredString && usage != 0)
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UsageOnStoredOnlyField, loc, property.Name));
                    return null;
                }

                return new FieldModel(property.Name, fieldName!, propTypeFqn,
                    fk, ValueShape.SingleValue, numericKind, encoding, 0, stored, fk == FieldKind.Numeric, isRequired, isNullable, canAssign, usage);
            }
            case LeanVectorAttribute:
            {
                int dim = ReadOption(attr, "Dimension", 0);
                if (dim <= 0)
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.MissingVectorDimension, loc, property.Name));
                    return null;
                }

                if (!IsFloatArray(underlying))
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnsupportedCollectionShape, loc, property.Name, propTypeFqn));
                    return null;
                }

                return new FieldModel(property.Name, fieldName!, propTypeFqn,
                    FieldKind.Vector, ValueShape.FloatArray, NumericKind.None, "None", dim, true, false, isRequired, isNullable, canAssign);
            }
            case LeanGeoPointAttribute:
            {
                if (underlying.ToDisplayString() != LeanGeoLocationTypeName)
                {
                    diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.InvalidGeoMapping, loc, property.Name));
                    return null;
                }
                return new FieldModel(property.Name, fieldName!, propTypeFqn,
                    FieldKind.GeoPoint, ValueShape.SingleValue, NumericKind.None, "None", 0, true, true, isRequired, isNullable, canAssign);
            }
            case LeanStoredAttribute:
            {
                if (IsString(underlying))
                {
                    return new FieldModel(property.Name, fieldName!, propTypeFqn,
                        FieldKind.StoredString, ValueShape.SingleValue, NumericKind.None, "None", 0, true, false, isRequired, isNullable, canAssign);
                }
                if (IsByteArray(underlying))
                {
                    return new FieldModel(property.Name, fieldName!, propTypeFqn,
                        FieldKind.StoredBinary, ValueShape.ByteArray, NumericKind.None, "None", 0, true, false, isRequired, isNullable, canAssign);
                }
                diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnsupportedPropertyType, loc, property.Name, propTypeFqn));
                return null;
            }
        }

        return null;
    }

    private static bool IsRequiredByDefault(IPropertySymbol property)
    {
        // An empty collection leaves nothing in the index, so only the attribute can require one.
        bool isCollection = property.Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String }
            || ResolveStringShape(UnwrapNullable(property.Type)) is (ValueShape.StringList, true);
        return !isCollection && (property.IsRequired
            || (property.Type.NullableAnnotation == NullableAnnotation.NotAnnotated && !property.Type.IsValueType && !IsNullableValueType(property.Type))
            || (property.Type.IsValueType && !IsNullableValueType(property.Type)));
    }

    private static T ReadOption<T>(AttributeData attribute, string name, T defaultValue) where T : struct
    {
        T value = defaultValue;
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == name && argument.Value.Value is T option)
                value = option;
        }
        return value;
    }

    private static (ValueShape Shape, bool Ok) ResolveStringShape(ITypeSymbol type)
    {
        if (IsString(type)) return (ValueShape.SingleValue, true);
        if (type is IArrayTypeSymbol { IsSZArray: true } arr && IsString(arr.ElementType)) return (ValueShape.StringArray, true);
        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            string def = named.ConstructedFrom.ToDisplayString();
            if (def == "System.Collections.Generic.IReadOnlyList<T>" && IsString(named.TypeArguments[0]))
                return (ValueShape.StringList, true);
        }
        // mark as collection-shape error if it looks like a collection
        if (type is IArrayTypeSymbol || type.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IEnumerable<T>"))
            return (ValueShape.StringList, false);
        return (ValueShape.SingleValue, false);
    }

    private static bool IsString(ITypeSymbol t) => t.SpecialType == SpecialType.System_String;
    private static bool IsByteArray(ITypeSymbol t)
        => t is IArrayTypeSymbol { IsSZArray: true } arr && arr.ElementType.SpecialType == SpecialType.System_Byte;
    private static bool IsFloatArray(ITypeSymbol t)
        => t is IArrayTypeSymbol { IsSZArray: true } arr && arr.ElementType.SpecialType == SpecialType.System_Single;

    private static NumericKind ClassifyNumeric(ITypeSymbol t)
    {
        switch (t.SpecialType)
        {
            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                return NumericKind.Integral;
            case SpecialType.System_Single:
            case SpecialType.System_Double:
                return NumericKind.FloatingPoint;
            case SpecialType.System_Decimal:
                return NumericKind.Decimal;
        }
        string name = t.ToDisplayString();
        return name switch
        {
            "System.DateTimeOffset" => NumericKind.DateTimeOffset,
            "System.DateOnly" => NumericKind.DateOnly,
            "System.TimeOnly" => NumericKind.TimeOnly,
            _ => NumericKind.None,
        };
    }

    private static string EncodingToString(int value) => value switch
    {
        0 => "None",
        1 => "UnixMilliseconds",
        2 => "UnixSeconds",
        3 => "UtcTicks",
        4 => "DateOnlyDayNumber",
        5 => "TimeOnlyTicks",
        6 => "DecimalAsString",
        _ => "None",
    };

    private static bool IsNullableValueType(ITypeSymbol t)
        => t is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

    private static ITypeSymbol UnwrapNullable(ITypeSymbol t)
    {
        if (t is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return n.TypeArguments[0];
        if (t.NullableAnnotation == NullableAnnotation.Annotated && t.IsReferenceType)
            return t.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        return t;
    }

    private static bool ContainsInvalidNameChar(string s)
    {
        foreach (char c in s)
        {
            if (c == '\0' || char.IsControl(c)) return true;
        }
        return false;
    }

    private static bool CanRoundTrip(FieldModel f)
    {
        // Vectors live in the vector store rather than StoredDocument.
        if (f.FieldKind == FieldKind.Vector) return false;
        if (!f.IsStored && f.FieldKind != FieldKind.StoredBinary) return false;
        if (f.ValueShape == ValueShape.StringList || f.ValueShape == ValueShape.StringArray) return true;
        return true;
    }
}

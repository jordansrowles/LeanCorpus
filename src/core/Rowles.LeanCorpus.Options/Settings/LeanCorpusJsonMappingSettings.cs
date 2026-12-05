namespace Rowles.LeanCorpus.Configuration.Settings;

/// <summary>Bindable JSON document mapping settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusJsonMappingSettings
{
    /// <summary>Gets or sets the separator between nested JSON property names in field names.</summary>
    public string? FieldNameSeparator { get; set; }

    /// <summary>Gets or sets the maximum JSON nesting depth.</summary>
    public int? MaxDepth { get; set; }

    /// <summary>Gets or sets the maximum length of a string indexed as a keyword field.</summary>
    public int? StringFieldMaxLength { get; set; }

    internal void Apply(JsonMappingDefaultOptions target)
    {
        target.FieldNameSeparator = FieldNameSeparator ?? target.FieldNameSeparator;
        target.MaxDepth = MaxDepth ?? target.MaxDepth;
        target.StringFieldMaxLength = StringFieldMaxLength ?? target.StringFieldMaxLength;
    }
}

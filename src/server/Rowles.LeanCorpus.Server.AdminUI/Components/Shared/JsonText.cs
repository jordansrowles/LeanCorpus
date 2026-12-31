using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Rowles.LeanCorpus.Server.AdminUI.Components.Shared;

/// <summary>Formats JSON elements as text for display and editing.</summary>
internal static class JsonText
{
    private static readonly JsonWriterOptions IndentedOptions = new()
    {
        Indented = true,
        // The text is rendered as encoded text, never as markup, so keep it readable rather than escaping HTML characters.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Writes the element with indentation, keeping each number's original text.</summary>
    internal static string Indented(JsonElement value)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, IndentedOptions))
            value.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }
}

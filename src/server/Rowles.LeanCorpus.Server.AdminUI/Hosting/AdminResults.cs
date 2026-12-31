using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.AdminUI.Hosting;

/// <summary>Builds results for input the Admin UI rejects before contacting the server.</summary>
internal static class AdminResults
{
    /// <summary>Largest JSON text the editors accept, in characters.</summary>
    internal const int MaximumJsonCharacters = 1_048_576;

    /// <summary>Deepest JSON nesting the editors accept.</summary>
    internal const int MaximumJsonDepth = 64;

    internal static ServiceResult<T> Invalid<T>(string code, string message) => Invalid<T>(new ApiFailure(code, message));

    internal static ServiceResult<T> Invalid<T>(ApiFailure failure) =>
        ServiceResult<T>.Failed(new ResponseMetadata(Guid.NewGuid().ToString("N"), ServerApiVersions.V1, DateTimeOffset.UtcNow), failure);

    /// <summary>Parses editor JSON into a contract, or explains why it cannot.</summary>
    internal static bool TryParse<T>(string? json, JsonTypeInfo<T> type, string subject, out T? value, out ApiFailure? failure)
    {
        value = default;
        failure = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"Enter the {subject} as JSON.");
            return false;
        }
        if (json.Length > MaximumJsonCharacters)
        {
            failure = new ApiFailure(ApiFailureCodes.RequestTooLarge, $"The {subject} is larger than {MaximumJsonCharacters:N0} characters.");
            return false;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth });
            value = document.RootElement.Deserialize(type);
        }
        catch (JsonException exception)
        {
            failure = new ApiFailure(ApiFailureCodes.InvalidJson, $"The {subject} is not valid. {JsonFailureText.Describe(exception)}");
            return false;
        }
        if (value is null)
        {
            failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"Enter the {subject} as a JSON object.");
            return false;
        }
        return true;
    }

    /// <summary>Parses a JSON object, such as a document, keeping its numbers exactly as written.</summary>
    internal static bool TryParseObject(string? json, string subject, out JsonElement value, out ApiFailure? failure)
    {
        value = default;
        failure = null;
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaximumJsonCharacters)
        {
            failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"Enter the {subject} as a JSON object of at most {MaximumJsonCharacters:N0} characters.");
            return false;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaximumJsonDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                failure = new ApiFailure(ApiFailureCodes.InvalidRequest, $"The {subject} must be a JSON object.");
                return false;
            }
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException exception)
        {
            failure = new ApiFailure(ApiFailureCodes.InvalidJson, $"The {subject} is not valid JSON. {JsonFailureText.Describe(exception)}");
            return false;
        }
    }
}

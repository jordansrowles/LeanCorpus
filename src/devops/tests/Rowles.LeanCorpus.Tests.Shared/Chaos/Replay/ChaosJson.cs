using System.Text.Json.Serialization;
using System.Text.Json;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

[JsonSourceGenerationOptions(UseStringEnumConverter = true, WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChaosReplayEnvelope))]
internal sealed partial class ChaosJson : JsonSerializerContext { }

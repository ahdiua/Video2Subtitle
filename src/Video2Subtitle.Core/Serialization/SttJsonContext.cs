using System.Text.Json.Serialization;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Projects;

namespace Video2Subtitle.Core.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(VadResult))]
[JsonSerializable(typeof(SttRequest))]
[JsonSerializable(typeof(SttResponse))]
[JsonSerializable(typeof(SttLogEntry))]
[JsonSerializable(typeof(CacheEntry))]
[JsonSerializable(typeof(ChunkParameters))]
[JsonSerializable(typeof(VadInputs))]
[JsonSerializable(typeof(TranscribeInputs))]
internal partial class SttJsonContext : JsonSerializerContext;

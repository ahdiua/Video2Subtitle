using System.Text.Json.Serialization;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(Token[]))]
[JsonSerializable(typeof(Cue[]))]
[JsonSerializable(typeof(FilmBible))]
public partial class V2sJsonContext : JsonSerializerContext;

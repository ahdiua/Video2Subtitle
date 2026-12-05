using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace Video2Subtitle.Core.Serialization;

internal static class LogJson
{
    internal static JsonSerializerOptions Options { get; } = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    internal static SttJsonContext Stt { get; } = new(new JsonSerializerOptions(SttJsonContext.Default.Options)
        { Encoder = Options.Encoder });
}

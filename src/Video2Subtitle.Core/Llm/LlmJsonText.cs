using System.Text;
using System.Text.Json;

namespace Video2Subtitle.Core.Llm;

internal static class LlmJsonText
{
    internal static string Extract(string content, LlmSchema schema, bool last = false)
    {
        ReadOnlySpan<byte> remaining = Encoding.UTF8.GetBytes(content);
        string? found = null;
        while (!remaining.IsEmpty)
        {
            if (remaining.StartsWith("<think>"u8))
            {
                int close = remaining.IndexOf("</think>"u8);
                if (close < 0) return found ?? "";
                remaining = remaining[(close + 8)..];
                continue;
            }
            var first = (char)remaining[0];
            bool candidate = (last && first is '{' or '[') || schema.Type switch
            {
                "object" => first == '{', "array" => first == '[', "string" => first == '"',
                "integer" or "number" => char.IsAsciiDigit(first) || first == '-', "boolean" => first is 't' or 'f', _ => false
            };
            if (!candidate)
            {
                remaining = remaining[1..];
                continue;
            }

            var reader = new Utf8JsonReader(remaining);
            try
            {
                using var value = JsonDocument.ParseValue(ref reader);
                found = value.RootElement.GetRawText();
                if (!last) return found;
                remaining = remaining[(int)reader.BytesConsumed..];
            }
            catch (JsonException)
            {
                if (!last) return Encoding.UTF8.GetString(remaining);
                // 跳过已经读入的内容，避免把未闭合对象中的子对象认成独立结果。
                try { while (reader.Read()) { } }
                catch (JsonException) { }
                remaining = remaining[(int)Math.Max(1, reader.BytesConsumed)..];
            }
        }
        return found ?? (last ? "" : content);
    }
}

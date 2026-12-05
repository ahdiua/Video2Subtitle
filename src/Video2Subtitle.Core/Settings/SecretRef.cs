using System.Text.Json;
using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Settings;

/// <summary>推荐 env:NAME。兼容字面值（不推荐），仅在内存中解析。</summary>
[JsonConverter(typeof(SecretRef.Converter))]
public sealed class SecretRef(string reference)
{
    private readonly string value = reference ?? throw new ArgumentNullException(nameof(reference));
    private bool IsEnvironment => value.StartsWith("env:", StringComparison.Ordinal);

    public string? Resolve() => !IsEnvironment ? value : value.Length > 4
        ? Environment.GetEnvironmentVariable(value[4..]) : null;

    internal string? ResolveEnvironment() => IsEnvironment ? Resolve() : null;

    public override string ToString()
    {
        string source = IsEnvironment ? value : "字面值";
        return $"{source} ({(string.IsNullOrWhiteSpace(Resolve()) ? "未设置" : "已设置")})";
    }

    public sealed class Converter : JsonConverter<SecretRef>
    {
        public override SecretRef Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            new(reader.GetString() ?? throw new JsonException("缺少密钥引用"));

        public override void Write(Utf8JsonWriter writer, SecretRef secret, JsonSerializerOptions options)
        {
            if (!secret.IsEnvironment)
                throw new JsonException("保存设置时请使用环境变量引用");
            writer.WriteStringValue(secret.value);
        }
    }
}

public interface ISecretProtector
{
    string Protect(string value);
    string Unprotect(string protectedValue);
}

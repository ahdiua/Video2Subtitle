using System.Text.Json;
using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Settings;

/// <summary>可保存环境变量引用和当前 Windows 用户的 DPAPI 密文。</summary>
[JsonConverter(typeof(SecretRef.Converter))]
public sealed class SecretRef(string reference)
{
    private readonly string value = reference ?? throw new ArgumentNullException(nameof(reference));
    private bool IsEnvironment => value.StartsWith("env:", StringComparison.Ordinal);
    private bool IsProtected => value.StartsWith("dpapi:", StringComparison.Ordinal);

    public static SecretRef Unconfigured { get; } = new("");
    public static SecretRef Protect(string key) => new("dpapi:" + Dpapi.Protect(key));

    public string? Resolve() => IsProtected ? Dpapi.Unprotect(value[6..]) : !IsEnvironment ? value : value.Length > 4
        ? Environment.GetEnvironmentVariable(value[4..]) : null;

    public string? Reference => IsEnvironment || IsProtected ? value : null;
    internal string? ResolveStored() => IsEnvironment || IsProtected ? Resolve() : null;

    public override string ToString()
    {
        if (IsProtected) return "DPAPI（已加密）";
        string source = IsEnvironment ? value : "字面值";
        return $"{source} ({(string.IsNullOrWhiteSpace(Resolve()) ? "未设置" : "已设置")})";
    }

    public sealed class Converter : JsonConverter<SecretRef>
    {
        public override SecretRef Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            new(reader.GetString() ?? throw new JsonException("缺少密钥引用"));

        public override void Write(Utf8JsonWriter writer, SecretRef secret, JsonSerializerOptions options)
        {
            if (secret.value.Length != 0 && !secret.IsEnvironment && !secret.IsProtected)
                throw new JsonException("保存设置时请使用环境变量引用或 DPAPI 密文");
            writer.WriteStringValue(secret.value);
        }
    }
}

public interface ISecretProtector
{
    string Protect(string value);
    string Unprotect(string protectedValue);
}

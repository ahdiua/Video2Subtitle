using Video2Subtitle.Core.Pipeline;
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
    internal string? ResolveStored(PipelineFailure keyFailure = PipelineFailure.None)
    {
        try { return IsEnvironment || IsProtected ? Resolve() : null; }
        catch (InvalidOperationException error) when (keyFailure != PipelineFailure.None)
        {
            error.WithFailure(keyFailure);
            throw;
        }
    }

    public override string ToString()
    {
        if (IsProtected) return Messages.DPAPIEncrypted;
        string source = IsEnvironment ? value : Messages.LiteralValue;
        return $"{source} ({(string.IsNullOrWhiteSpace(Resolve()) ? Messages.NotSet : Messages.KeySet)})";
    }

    public sealed class Converter : JsonConverter<SecretRef>
    {
        public override SecretRef Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            new(reader.GetString() ?? throw new JsonException(Messages.MissingAPIKeyReference).WithFailure(PipelineFailure.OpenRouterKey));

        public override void Write(Utf8JsonWriter writer, SecretRef secret, JsonSerializerOptions options)
        {
            if (secret.value.Length != 0 && !secret.IsEnvironment && !secret.IsProtected)
                throw new JsonException(Messages.SaveKeysUsingEnvironmentVariableReferencesOrDPAPI);
            writer.WriteStringValue(secret.value);
        }
    }
}

public interface ISecretProtector
{
    string Protect(string value);
    string Unprotect(string protectedValue);
}

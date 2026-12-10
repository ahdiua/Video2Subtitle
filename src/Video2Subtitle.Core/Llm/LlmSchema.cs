using System.Text.Json;
using System.Text.Json.Nodes;

namespace Video2Subtitle.Core.Llm;

public sealed record LlmProperty(string Name, LlmSchema Schema, bool Required = true);

public sealed record LlmSchema
{
    private LlmSchema(string type) => Type = type;
    public string Type { get; }
    public string? Description { get; init; }
    public bool Nullable { get; init; }
    private LlmProperty[] Fields { get; init; } = [];
    private LlmSchema? Items { get; init; }
    private string[]? Values { get; init; }

    public static LlmSchema Object(params LlmProperty[] fields) => new("object") { Fields = fields };
    public static LlmSchema Array(LlmSchema items) => new("array") { Items = items };
    public static LlmSchema String(params string[] values) => new("string") { Values = values.Length == 0 ? null : values };
    public static LlmSchema Integer() => new("integer");
    public static LlmSchema Number() => new("number");
    public static LlmSchema Boolean() => new("boolean");
    public static LlmSchema TranslationItems { get; } = Object(new LlmProperty("items",
        Array(Object(new("id", Integer()), new("zh", String()), new("src_fix", String() with { Nullable = true }, Required: false)))));
    public static LlmSchema ProofreadFixes { get; } = Object(new LlmProperty("fixes",
        Array(Object(new("id", Integer()), new("src_fix", String())))));

    public JsonObject ToVertex() => Render(strict: false);
    internal JsonObject StrictJsonSchema() => Render(strict: true);
    public JsonObject ToOpenRouter(string name) => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject { ["name"] = name, ["strict"] = true, ["schema"] = Render(strict: true) }
    };

    private JsonObject Render(bool strict, bool optional = false)
    {
        bool allowNull = Nullable || (strict && optional);
        var node = new JsonObject { ["type"] = Type };
        if (allowNull && strict) node["type"] = new JsonArray(Type, "null");
        if (allowNull && !strict) node["nullable"] = true;
        if (Description != null) node["description"] = Description;
        if (Values != null)
        {
            var values = new JsonArray();
            // 转成 JsonNode? 走非泛型 Add：泛型 Add<T> 在裁剪发布时会报不安全
            foreach (string value in Values) values.Add((JsonNode?)value);
            if (allowNull && strict) values.Add((JsonNode?)null);
            node["enum"] = values;
        }
        if (Items != null) node["items"] = Items.Render(strict);
        if (Type == "object")
        {
            var properties = new JsonObject();
            var required = new JsonArray();
            var order = new JsonArray();
            foreach (var field in Fields)
            {
                properties.Add(field.Name, field.Schema.Render(strict, !field.Required));
                order.Add((JsonNode?)field.Name);
                if (strict || field.Required) required.Add((JsonNode?)field.Name);
            }
            node["properties"] = properties;
            node["required"] = required;
            if (strict) node["additionalProperties"] = false;
            else node["propertyOrdering"] = order;
        }
        return node;
    }

    internal bool Matches(JsonElement value, bool strict, bool optional = false)
    {
        if (value.ValueKind == JsonValueKind.Null) return Nullable || (strict && optional);
        return Type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object && Fields.All(f =>
                value.TryGetProperty(f.Name, out var child) ? f.Schema.Matches(child, strict, !f.Required) : !strict && !f.Required)
                && (!strict || value.EnumerateObject().All(p => Fields.Any(f => f.Name == p.Name))),
            "array" => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(item => Items!.Matches(item, strict)),
            "string" => value.ValueKind == JsonValueKind.String && (Values == null || Values.Contains(value.GetString())),
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var n) && decimal.IsInteger(n),
            "number" => value.ValueKind == JsonValueKind.Number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false
        };
    }
}

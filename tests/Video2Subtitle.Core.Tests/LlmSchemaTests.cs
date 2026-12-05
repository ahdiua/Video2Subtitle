using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class LlmSchemaTests
{
    [Fact]
    public void VertexTranslationSnapshot()
    {
        var expected = JsonNode.Parse("""
            {"type":"object","propertyOrdering":["items"],"required":["items"],"properties":{
              "items":{"type":"array","items":{"type":"object","propertyOrdering":["id","zh","src_fix"],"required":["id","zh"],
                "properties":{"id":{"type":"integer"},"zh":{"type":"string"},"src_fix":{"type":"string"}}}}
            }}
            """);
        Assert.True(JsonNode.DeepEquals(expected, LlmSchema.TranslationItems.ToVertex()));
    }

    [Fact]
    public void StrictTranslationSnapshot()
    {
        var expected = JsonNode.Parse("""
            {"type":"json_schema","json_schema":{"name":"translate","strict":true,"schema":{
              "type":"object","additionalProperties":false,"required":["items"],"properties":{
                "items":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","zh","src_fix"],
                  "properties":{"id":{"type":"integer"},"zh":{"type":"string"},"src_fix":{"type":["string","null"]}}}}
            }}}}
            """);
        Assert.True(JsonNode.DeepEquals(expected, LlmSchema.TranslationItems.ToOpenRouter("translate")));
    }

    [Fact]
    public void NullableEnumKeepsDescriptionAndAllowsNullInStrictSchema()
    {
        var schema = LlmSchema.String("a", "b") with { Nullable = true, Description = "可用值" };
        Assert.True(JsonNode.DeepEquals(schema.ToVertex(), JsonNode.Parse("""
            {"type":"string","nullable":true,"enum":["a","b"],"description":"可用值"}
            """)));
        Assert.True(JsonNode.DeepEquals(schema.ToOpenRouter("enum")["json_schema"]!["schema"], JsonNode.Parse("""
            {"type":["string","null"],"enum":["a","b",null],"description":"可用值"}
            """)));
    }
}

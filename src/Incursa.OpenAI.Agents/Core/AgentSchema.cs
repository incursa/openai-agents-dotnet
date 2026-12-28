using System.Text.Json;
using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents;

// Validate the structural constraints of strict tool contracts before crossing an invocation boundary.
internal static class AgentSchema
{
    internal static AgentFinalOutput? ReadOutput(AgentFinalOutput? output, AgentOutputContract contract)
    {
        if (output is null)
        {
            return null;
        }

        try
        {
            var value = output.StructuredValue ?? JsonNode.Parse(output.Text ?? string.Empty);
            return value is not null && Matches(value, contract.Schema)
                ? output with { StructuredValue = value, OutputType = contract.ClrType, Text = output.Text ?? value.ToJsonString() }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool Matches(JsonNode? value, JsonNode schema)
        => Matches(value, schema, schema, 0);

    private static bool Matches(JsonNode? value, JsonNode schema, JsonNode root, int depth)
    {
        if (depth > 64)
        {
            throw new InvalidOperationException("The schema exceeds the supported nesting depth.");
        }

        if (schema is not JsonObject obj)
        {
            return schema.GetValue<bool>();
        }

        if (obj["$ref"] is JsonValue reference)
        {
            string path = Uri.UnescapeDataString(reference.GetValue<string>());
            if (path != "#" && !path.StartsWith("#/", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Only local schema references are supported.");
            }

            JsonNode? target = root;
            foreach (string segment in path.Split('/').Skip(1))
            {
                target = target?[segment.Replace("~1", "/").Replace("~0", "~")];
            }

            if (target is null || !Matches(value, target, root, depth + 1))
            {
                return false;
            }
        }

        if (obj["type"] is JsonArray types && !types.Any(type => IsType(value, type?.ToString()))
            || obj["type"] is JsonValue type && !IsType(value, type.ToString())
            || obj["enum"] is JsonArray allowed && !allowed.Any(entry => JsonNode.DeepEquals(entry, value))
            || obj.ContainsKey("const") && !JsonNode.DeepEquals(obj["const"], value)
            || obj["anyOf"] is JsonArray any && !any.Any(entry => Matches(value, entry!, root, depth + 1))
            || obj["allOf"] is JsonArray all && !all.All(entry => Matches(value, entry!, root, depth + 1)))
        {
            return false;
        }

        if (value is JsonObject properties)
        {
            if (obj["required"] is JsonArray required && required.Any(name => name is not JsonValue key
                || !key.TryGetValue<string>(out var text) || !properties.ContainsKey(text)))
            {
                return false;
            }

            foreach (var pair in properties)
            {
                JsonNode? child = obj["properties"]?[pair.Key] ?? obj["additionalProperties"];
                if (child is not null && !Matches(pair.Value, child, root, depth + 1))
                {
                    return false;
                }
            }
        }

        return value is not JsonArray items || obj["items"] is not JsonNode itemSchema
            || items.All(item => Matches(item, itemSchema, root, depth + 1));
    }

    private static bool IsType(JsonNode? value, string? type) => type switch
    {
        "null" => value is null,
        "boolean" => value?.GetValueKind() is JsonValueKind.False or JsonValueKind.True,
        "string" => value?.GetValueKind() == JsonValueKind.String,
        "number" => value?.GetValueKind() == JsonValueKind.Number,
        "integer" => value?.GetValueKind() == JsonValueKind.Number && value.AsValue().TryGetValue<long>(out _)
            || value is JsonValue number && number.TryGetValue<int>(out _),
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        _ => false,
    };
}

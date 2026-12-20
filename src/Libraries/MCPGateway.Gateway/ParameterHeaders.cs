using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace MCPGateway.Gateway;

internal static class ParameterHeaders
{
    private const string Annotation = "x-mcp-header";

    private enum Location { Root, Property, Unreachable }

    // The SDK checks names and types along properties paths. Walk only
    // subschemas in the validated Draft 2020-12 document. Literal data
    // (examples, defaults, etc.) and map keys can contain the same name.
    internal static bool ValidLocations(JsonElement schema) => ValidLocations(schema, Location.Root);

    private static bool ValidLocations(JsonElement schema, Location location)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return true;

        foreach (var member in schema.EnumerateObject())
        {
            switch (member.Name)
            {
                case Annotation when location != Location.Property:
                    return false;
                case "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas" or "dependencies":
                    var childLocation = location != Location.Unreachable && member.NameEquals("properties")
                        ? Location.Property : Location.Unreachable;
                    foreach (var child in member.Value.EnumerateObject())
                        if (!ValidLocations(child.Value, childLocation))
                            return false;
                    break;
                case "allOf" or "anyOf" or "oneOf" or "prefixItems":
                    foreach (var child in member.Value.EnumerateArray())
                        if (!ValidLocations(child, Location.Unreachable))
                            return false;
                    break;
                case "not" or "if" or "then" or "else" or "items" or "contains" or "additionalItems" or
                    "additionalProperties" or "propertyNames" or "unevaluatedItems" or "unevaluatedProperties" or "contentSchema":
                    if (!ValidLocations(member.Value, Location.Unreachable))
                        return false;
                    break;
            }
        }
        return true;
    }

    internal static bool Match(JsonElement schema, IDictionary<string, JsonElement>? arguments, IHeaderDictionary headers)
    {
        if (!schema.TryGetProperty("properties", out var properties))
            return true;
        foreach (var member in properties.EnumerateObject())
        {
            var value = default(JsonElement);
            arguments?.TryGetValue(member.Name, out value);
            if (!MatchesProperty(member.Value, value, headers))
                return false;
        }
        return true;
    }

    private static bool MatchesProperty(JsonElement schema, JsonElement value, IHeaderDictionary headers)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return true;
        if (schema.TryGetProperty(Annotation, out var annotation) &&
            !MatchesValue(headers, "Mcp-Param-" + annotation.GetString(), schema, value))
            return false;
        if (schema.TryGetProperty("properties", out var children))
        {
            foreach (var child in children.EnumerateObject())
            {
                var nested = default(JsonElement);
                if (value.ValueKind == JsonValueKind.Object)
                    value.TryGetProperty(child.Name, out nested);
                if (!MatchesProperty(child.Value, nested, headers))
                    return false;
            }
        }
        return true;
    }

    private static bool MatchesValue(IHeaderDictionary headers, string key, JsonElement schema, JsonElement value)
    {
        var present = headers.TryGetValue(key, out var fields);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return !present;
        if (fields is not [string field] || Decode(field) is not { } decoded)
            return false;

        var type = schema.GetProperty("type");
        bool Allows(string name) => type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(item => item.ValueEquals(name))
            : type.ValueEquals(name);

        return value.ValueKind switch
        {
            JsonValueKind.String => Allows("string") && value.ValueEquals(decoded),
            JsonValueKind.True or JsonValueKind.False => Allows("boolean") && decoded == value.GetRawText(),
            JsonValueKind.Number => Allows("integer") && MatchesInteger(value, decoded),
            _ => false
        };
    }

    private static bool MatchesInteger(JsonElement value, string decoded)
    {
        // Compare numeric JSON values exactly, including exponent and fractional
        // notation, without allowing floating-point rounding to hide a mismatch.
        if (!value.TryGetDecimal(out var number) || number is < -9007199254740991 or > 9007199254740991 ||
            !JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement((long)number)))
            return false;
        try
        {
            return JsonElement.DeepEquals(value, JsonElement.Parse(decoded));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string? Decode(string field)
    {
        const string prefix = "=?base64?";
        if (!field.StartsWith(prefix, StringComparison.Ordinal) || !field.EndsWith("?=", StringComparison.Ordinal))
            return field.Any(c => c is < ' ' or > '~') ? null : field;
        if (field.Length < prefix.Length + 2)
            return null;
        var payload = field[prefix.Length..^2];
        try
        {
            var bytes = Convert.FromBase64String(payload);
            return Convert.ToBase64String(bytes) == payload ? StrictUtf8.GetString(bytes) : null;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }
}

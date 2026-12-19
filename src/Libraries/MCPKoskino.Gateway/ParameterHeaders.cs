using System.Text.Json;

namespace MCPKoskino.Gateway;

internal static class ParameterHeaders
{
    private const string Annotation = "x-mcp-header";

    // The SDK validates names and types along properties paths but skips
    // other branches. An annotation in any such branch invalidates the tool.
    internal static bool ValidLocations(JsonElement schema, bool property = false, bool reachable = true)
    {
        if (schema.ValueKind == JsonValueKind.Array)
            return schema.EnumerateArray().All(item => ValidLocations(item, reachable: false));
        if (schema.ValueKind != JsonValueKind.Object)
            return true;

        foreach (var member in schema.EnumerateObject())
        {
            if (member.NameEquals(Annotation) && !property)
                return false;
            if (member.NameEquals("properties") && member.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var child in member.Value.EnumerateObject())
                    if (!ValidLocations(child.Value, property: reachable, reachable: reachable))
                        return false;
            }
            else if (!ValidLocations(member.Value, reachable: false))
                return false;
        }
        return true;
    }
}

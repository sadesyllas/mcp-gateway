using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPGateway.Gateway;

// Retain the backend key only in protected state. Fresh portal keys prevent a
// response from one prompt satisfying another, even for identical calls.
internal sealed partial record FormPrompt(string Key, JsonObject Schema)
{
    private static readonly EvaluationOptions Formats = new() { RequireFormatValidation = true };

    [GeneratedRegex(@"password|passphrase|api[ _-]?key|access[ _-]?token|refresh[ _-]?token|secret|credential|credit[ _-]?card|cvv",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Credential();

    internal static (FormPrompt Prompt, InputRequest Request) Parse(string backend, string key, JsonNode? value)
    {
        if (value is not JsonObject request || (string?)request["method"] != "elicitation/create" ||
            request.Any(p => p.Key is not ("method" or "params")) || request["params"] is not JsonObject args ||
            args.Any(p => p.Key is not ("mode" or "message" or "requestedSchema" or "_meta")) ||
            args.ContainsKey("mode") && (string?)args["mode"] != "form" ||
            args["message"]?.GetValue<string>() is not { Length: > 0 and <= 4096 } message ||
            args["requestedSchema"] is not JsonObject schema || schema.ToJsonString().Length > 65536 ||
            Credential().IsMatch(message) || !ValidSchema(schema))
            throw new InvalidDataException();

        args.Remove("_meta");
        args["message"] = $"Backend {backend} (never enter credentials or payment details): {message}";
        return (new(key, schema), request.Deserialize<InputRequest>(McpJsonUtilities.DefaultOptions)!);
    }

    // Clients can render option values, labels and defaults as well as
    // descriptions. Inspect decoded strings at every depth of the flat form.
    private static bool RequestsCredential(JsonNode? node) => node switch
    {
        JsonObject obj => obj.Any(p => Credential().IsMatch(p.Key) || RequestsCredential(p.Value)),
        JsonArray array => array.Any(RequestsCredential),
        JsonValue value when value.TryGetValue<string>(out var text) => Credential().IsMatch(text),
        _ => false
    };

    private static bool ValidSchema(JsonObject schema)
    {
        if ((string?)schema["type"] != "object" || schema["properties"] is not JsonObject { Count: <= 64 } fields ||
            schema.Any(p => p.Key is not ("type" or "properties" or "required" or "$schema")) ||
            schema.ContainsKey("$schema") && (string?)schema["$schema"] != "https://json-schema.org/draft/2020-12/schema" ||
            schema.ContainsKey("required") && schema["required"]!.AsArray().Any(n => !fields.ContainsKey(n!.GetValue<string>())))
            return false;
        if (RequestsCredential(fields) || fields.Any(p => p.Value is not JsonObject field || !ValidField(field)))
            return false;
        // Only local, flat constraints may reach the evaluator. No upstream
        // refs, patterns, identifiers or external schema resolution.
        return MetaSchemas.Draft202012.Evaluate(JsonSerializer.SerializeToElement(schema)).IsValid;
    }

    private static bool ValidField(JsonObject field)
    {
        bool Only(params string[] keys) => field.All(p => p.Key is "type" or "title" or "description" or "default" || keys.Contains(p.Key));
        bool valid = (string?)field["type"] switch
        {
            "boolean" => Only(),
            "number" or "integer" => Only("minimum", "maximum"),
            "string" when field.ContainsKey("enum") || field.ContainsKey("oneOf") =>
                Only("enum", "oneOf", "enumNames") && Options(field, "oneOf"),
            "string" => Only("minLength", "maxLength", "format") &&
                (!field.ContainsKey("format") || (string?)field["format"] is "email" or "uri" or "date" or "date-time"),
            "array" => Only("items", "minItems", "maxItems") && field["items"] is JsonObject items &&
                items.All(p => p.Key is "type" or "enum" or "anyOf") && Options(items, "anyOf"),
            _ => false
        };
        return valid && (!field.ContainsKey("default") || Matches(field, JsonSerializer.SerializeToElement(field["default"])));
    }

    private static bool Options(JsonObject node, string titled)
    {
        if (node["enum"] is JsonArray { Count: > 0 and <= 256 } values)
            return (string?)node["type"] == "string" && !node.ContainsKey(titled) &&
                values.All(v => v?.GetValue<string>() != null) &&
                (!node.ContainsKey("enumNames") || node["enumNames"] is JsonArray titles && titles.Count == values.Count &&
                    titles.All(t => t?.GetValue<string>() != null));
        return !node.ContainsKey("enum") && !node.ContainsKey("enumNames") &&
            (!node.ContainsKey("type") || (string?)node["type"] == "string") &&
            node[titled] is JsonArray { Count: > 0 and <= 256 } choices &&
            choices.All(c => c is JsonObject { Count: 2 } && c["const"]?.GetValue<string>() != null && c["title"]?.GetValue<string>() != null);
    }

    private static bool Matches(JsonObject schema, JsonElement content) =>
        JsonSchema.FromText(schema.ToJsonString()).Evaluate(content, Formats).IsValid;

    internal InputResponse Answer(InputResponse answer)
    {
        var raw = answer.RawValue;
        if (raw.EnumerateObject().Any(p => p.Name is not ("action" or "content" or "_meta")) ||
            !raw.TryGetProperty("action", out var action) || action.GetString() is not ("accept" or "decline" or "cancel"))
            throw new InvalidDataException();
        var typed = answer.Deserialize(InputResponse.ElicitResultJsonTypeInfo)!;
        bool supplied = raw.TryGetProperty("content", out var content);
        if (typed.Action == "accept")
        {
            if (!supplied || content.ValueKind != JsonValueKind.Object ||
                content.EnumerateObject().Any(p => !Schema["properties"]!.AsObject().ContainsKey(p.Name)) || !Matches(Schema, content))
                throw new InvalidDataException();
        }
        else if (supplied)
            throw new InvalidDataException();
        return InputResponse.FromElicitResult(new ElicitResult { Action = typed.Action, Content = typed.Content });
    }
}

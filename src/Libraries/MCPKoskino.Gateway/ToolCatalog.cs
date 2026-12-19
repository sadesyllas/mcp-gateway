using System.Text.Json;
using Json.Schema;
using MCPKoskino.Configuration;
using MCPKoskino.Observability;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MCPKoskino.Gateway;

internal static class ToolCatalog
{
    internal static bool Allowed(BackendDefinition backend, string name) =>
        name.Length > 0 && name.Length + backend.Code.Length + 2 <= 128 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') &&
        (backend.Options.AllowAll || backend.Options.Allow.Contains(name)) && !backend.Options.Deny.Contains(name);

    // Check the upstream schema as data against a local meta-schema. Never
    // compile upstream references or resolve remote URLs while listing.
    private static bool ValidSchema(JsonElement schema) =>
        schema.ValueKind != JsonValueKind.Undefined && MetaSchemas.Draft202012.Evaluate(schema).IsValid;

    internal static async Task<Dictionary<string, Tool>> DiscoverAsync(
        McpClient client, BackendDefinition backend, CancellationToken ct)
    {
        var tools = new Dictionary<string, Tool>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var count = 0;
        var excluded = false;
        do
        {
            ct.ThrowIfCancellationRequested();
            if (cursors.Count >= backend.Options.MaxPages)
                throw new InvalidDataException();
            var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct);
            foreach (var tool in page.Tools)
            {
                ct.ThrowIfCancellationRequested();
                if (++count > backend.Options.MaxTools)
                    throw new InvalidDataException();

                var name = tool.Name;
                if (string.IsNullOrEmpty(name) || !names.Add(name) || !Allowed(backend, name) ||
                    !ValidSchema(tool.InputSchema) || !ParameterHeaders.ValidLocations(tool.InputSchema) ||
                    (tool.OutputSchema is { } output && !ValidSchema(output)))
                {
                    if (name != null)
                        tools.Remove(name);
                    excluded = true;
                    continue;
                }

                // Validate MCP header annotations and reconstruct Mcp-Param-*
                // from arguments using the SDK's cache for this session only.
                try
                {
                    client.AddKnownTools([tool]);
                }
                catch (ArgumentException)
                {
                    excluded = true;
                    continue;
                }
                tools.Add(name, new Tool
                {
                    Name = backend.Code + "__" + name,
                    Title = tool.Title,
                    Description = tool.Description,
                    InputSchema = tool.InputSchema,
                    OutputSchema = tool.OutputSchema,
                    Annotations = tool.Annotations
                });
            }
            cursor = page.NextCursor;
            if (cursor != null && !cursors.Add(cursor))
                throw new InvalidDataException();
        } while (cursor != null);
        if (excluded)
        {
            using var policy = PortalTelemetry.Begin(Operation.ToolPolicy, backend: backend);
            policy?.Complete(Outcome.Rejected);
        }
        return tools;
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using MCPGateway.Observability;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPGateway.Backends;

// Per dispatch. Never share an MCP message, its transport or any credentials
// with a hook. Construct both payloads from the same allowlisted fields.
internal sealed class ToolHooks(string portal, BackendDefinition backend, IHttpMessageHandlerFactory handlers)
{
    internal static string Name(BackendDefinition backend) => $"Hooks:{backend.Id}";

    internal McpProtocolException? Failure { get; private set; }
    internal bool Modern { get; set; }
    internal bool Correlated { get; set; }
    private bool hasStructured;
    private JsonObject? payload;

    internal async Task BeforeAsync(WireExchange exchange, EndpointHandler owner, CancellationToken ct)
    {
        payload = exchange.HookPayload(portal, backend.Id);
        if (backend.Hooks!.Before is { } before)
            await CheckAsync(before, Operation.BeforeHook, owner, ct);
    }

    internal Task AfterAsync(JsonObject? response, EndpointHandler owner, CancellationToken ct)
    {
        payload!["response"] = response ?? new JsonObject { ["isError"] = true };
        return CheckAsync(backend.Hooks!.After!, Operation.AfterHook, owner, ct);
    }

    // The SDK accepts sampling blocks in its general content collection.
    // Only the tools/call subset may reach the after service. Check required
    // wire fields before the SDK can normalize missing or null values.
    internal void Validate(JsonObject result)
    {
        hasStructured = result.TryGetPropertyValue("structuredContent", out var structured);
        if (!Modern && hasStructured && structured is not JsonObject ||
            result.TryGetPropertyValue("isError", out var error) && error?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) ||
            !ValidMetadata(result) || !result["content"]!.AsArray().All(ValidBlock))
            throw new InvalidDataException();
    }

    private static bool ValidMetadata(JsonObject item) =>
        !item.TryGetPropertyValue("_meta", out var metadata) || metadata is JsonObject;

    private static bool ValidBlock(JsonNode? item)
    {
        static bool Text(JsonObject obj, string field) => obj[field]?.GetValueKind() == JsonValueKind.String;

        if (item is not JsonObject block || !ValidMetadata(block))
            return false;
        return (string?)block["type"] switch
        {
            "text" => Text(block, "text"),
            "image" or "audio" => Text(block, "data") && Text(block, "mimeType"),
            "resource_link" => Text(block, "uri") && Text(block, "name"),
            "resource" => block["resource"] is JsonObject resource && ValidMetadata(resource) && Text(resource, "uri") &&
                (Text(resource, "text") && !resource.ContainsKey("blob") || Text(resource, "blob") && !resource.ContainsKey("text")),
            _ => false
        };
    }

    internal JsonObject? Response(CallToolResult result, bool pending)
    {
        if (pending)
            return new() { ["resultType"] = "input_required" };
        if (result.IsError == true)
            return null;

        // Serialize only SDK-decoded output. Content blocks and embedded
        // resources can carry their own MCP metadata, separate from the result.
        var content = JsonSerializer.SerializeToNode(result.Content, McpJsonUtilities.DefaultOptions)!.AsArray();
        foreach (var block in content)
        {
            block!.AsObject().Remove("_meta");
            if (block["resource"] is JsonObject resource)
                resource.Remove("_meta");
        }
        var response = new JsonObject { ["content"] = content };
        // The SDK maps both an absent field and explicit JSON null to null.
        if (hasStructured)
            response["structuredContent"] = JsonSerializer.SerializeToNode(result.StructuredContent);
        return response;
    }

    private async Task CheckAsync(Uri endpoint, Operation stage, EndpointHandler owner, CancellationToken ct)
    {
        using var operation = PortalTelemetry.Begin(stage, backend: backend);
        var before = stage == Operation.BeforeHook;
        var code = (McpErrorCode)(before ? -32010 : -32011);
        // Keep only a public failure across the SDK boundary, even when
        // cancellation races an HTTP refusal or wraps the transport exception.
        Failure = new(before ? "Tool request blocked." : "Tool response withheld.", code);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var client = new HttpMessageInvoker(handlers.CreateHandler(Name(backend)), disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload!.ToJsonString(), Encoding.UTF8, "application/json"),
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            using var reply = await client.SendAsync(request, ct);
            var (success, message) = await DecisionAsync(reply.Content, owner, ct);
            ct.ThrowIfCancellationRequested();
            if (reply.IsSuccessStatusCode && success && (!before || owner.Remaining > 0))
            {
                Failure = null;
                operation?.Complete(Outcome.Success);
                return;
            }
            if (!success)
                Failure = new(message!, code);
            operation?.Complete(success ? Outcome.Error : Outcome.Rejected);
        }
        catch (OperationCanceledException)
        {
            operation?.Complete(Outcome.Cancelled);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            operation?.Complete(Outcome.Unavailable);
        }
        throw new InvalidDataException();
    }

    private static async Task<(bool Success, string? Message)> DecisionAsync(HttpContent content,
        EndpointHandler owner, CancellationToken ct)
    {
        // Read to EOF, including chunked replies, with one byte for overflow.
        var limit = (int)Math.Min(8192, owner.Remaining);
        if (content.Headers.ContentLength > limit)
            throw new InvalidDataException();
        using var stream = await content.ReadAsStreamAsync(ct);
        var bytes = new byte[limit + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
        owner.Remaining -= count;
        if (count > limit)
            throw new InvalidDataException();

        using var document = JsonDocument.Parse(bytes.AsMemory(0, count), new() { AllowDuplicateProperties = false });
        var reply = document.RootElement;
        if (reply.EnumerateObject().Any(p => p.Name is not ("success" or "message")))
            throw new InvalidDataException();
        var allowed = reply.GetProperty("success").GetBoolean();
        if (!reply.TryGetProperty("message", out var field) && allowed)
            return (true, null);

        // The trusted service is responsible for meaning. Accept only
        // short plain text, with no markup, control characters or URL syntax.
        if (field.GetString() is not { Length: > 0 and <= 256 } message || !message.Any(char.IsLetterOrDigit) ||
            message.Any(c => !char.IsLetterOrDigit(c) && !" .,!?'()-".Contains(c)) ||
            message.Split(' ').Any(word => word.TrimEnd('.').Contains('.')))
            throw new InvalidDataException();
        return (allowed, message);
    }
}

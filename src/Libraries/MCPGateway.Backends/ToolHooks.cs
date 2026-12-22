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
    private JsonObject? payload;

    internal async Task BeforeAsync(WireExchange exchange, EndpointHandler owner, CancellationToken ct)
    {
        payload = exchange.HookPayload(portal, backend.Id);
        if (backend.Hooks!.Before is { } before)
            await CheckAsync(before, Operation.BeforeHook, owner, ct);
    }

    internal async Task AfterAsync(CallToolResult? result, EndpointHandler owner, CancellationToken ct)
    {
        if (backend.Hooks!.After is { } after && owner.Correlated)
        {
            payload!["response"] = Response(result, owner.Pending != null);
            await CheckAsync(after, Operation.AfterHook, owner, ct);
        }
    }

    private static JsonObject Response(CallToolResult? result, bool pending)
    {
        if (pending)
            return new() { ["resultType"] = "input_required" };
        if (result == null || result.IsError == true)
            return new() { ["isError"] = true };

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
        if (result.StructuredContent is { } structured)
            response["structuredContent"] = JsonSerializer.SerializeToNode(structured);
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

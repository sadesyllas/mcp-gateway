using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCPGateway.Backends;

// Keep SDK tool/header construction and result decoding, but take control of
// the MRTR boundary before the SDK can respond to input on the caller's behalf.
internal sealed class WireExchange(JsonObject request, bool dispatching)
{
    private readonly JsonNode? sdkId = request["id"]?.DeepClone();
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
    internal bool Notification => sdkId == null;

    internal static async Task<WireExchange> PrepareAsync(HttpRequestMessage http, bool dispatching, bool forms, CancellationToken ct)
    {
        var request = (await JsonNode.ParseAsync(await http.Content!.ReadAsStreamAsync(ct), cancellationToken: ct))!.AsObject();
        var exchange = new WireExchange(request, dispatching);
        if (dispatching)
        {
            if (exchange.Notification || (string?)request["method"] != "tools/call")
                throw new InvalidDataException();
            // The SDK may restart its request counter when a new replica connects.
            request["id"] = Guid.NewGuid().ToString("N");
            if (forms)
                request["params"]!["_meta"]!["io.modelcontextprotocol/clientCapabilities"] =
                    new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } };
        }
        http.Content.Dispose();
        http.Content = Json(request);
        return exchange;
    }

    internal JsonObject HookPayload(string portal, string backend) => new()
    {
        ["id"] = request["id"]!.DeepClone(),
        ["portalId"] = portal,
        ["backendId"] = backend,
        ["tool"] = request["params"]!["name"]!.DeepClone(),
        ["arguments"] = request["params"]!["arguments"]?.DeepClone() ?? new JsonObject()
    };

    private static StringContent Json(JsonNode node) => new(node.ToJsonString(), Encoding.UTF8, "application/json");

    // SseParser discards unfinished events at EOF. Require a blank line
    // after event fields, but allow trailing comments with any SSE line ending.
    private static bool CompleteEvent(MemoryStream body)
    {
        ReadOnlySpan<byte> bytes = body.GetBuffer().AsSpan(0, (int)body.Length);
        var pending = false;
        while (!bytes.IsEmpty)
        {
            var end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
            if (end < 0)
                return !pending && bytes[0] == ':';
            if (end == 0)
                pending = false;
            else if (bytes[0] != ':')
                pending = true;
            bytes = bytes[(end + (bytes[end..].StartsWith("\r\n"u8) ? 2 : 1))..];
        }
        return !pending;
    }

    private static bool IsNotification(JsonObject message)
    {
        const string prefix = "notifications/";
        return (string?)message["jsonrpc"] == "2.0" &&
            (string?)message["method"] is { } method && method.StartsWith(prefix, StringComparison.Ordinal) &&
            method.Length > prefix.Length && !message.ContainsKey("id") &&
            !message.ContainsKey("result") && !message.ContainsKey("error") &&
            (!message.ContainsKey("params") || message["params"] is JsonObject);
    }

    internal async Task<JsonObject?> ReceiveAsync(HttpResponseMessage response, Stream stream, ToolHooks? after, CancellationToken ct)
    {
        // Do not act on a prefix. A partial HTTP body, incomplete SSE event,
        // second terminal message or duplicate key invalidates the response.
        using var body = new MemoryStream();
        await stream.CopyToAsync(body, ct);
        body.Position = 0;
        JsonObject? envelope = null;
        switch (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant())
        {
            case "application/json":
                envelope = JsonNode.Parse(body, documentOptions: Strict)?.AsObject();
                break;
            case "text/event-stream":
                if (!CompleteEvent(body))
                    throw new InvalidDataException();
                await foreach (var item in SseParser.Create(body, (_, data) => JsonNode.Parse(data, documentOptions: Strict))
                    .EnumerateAsync(ct))
                {
                    if (item.EventType != "message" || item.Data is not JsonObject message || envelope != null)
                        throw new InvalidDataException();
                    if (IsNotification(message))
                        continue;
                    envelope = message;
                }
                break;
        }
        if (envelope == null || (string?)envelope["jsonrpc"] != "2.0" || !JsonNode.DeepEquals(request["id"], envelope["id"]) ||
            envelope.ContainsKey("method") || envelope.ContainsKey("error") == envelope.ContainsKey("result"))
            throw new InvalidDataException();

        // An HTTP refusal can carry a correlated RPC error. Only complete
        // errors qualify for the hook, never a success body on a failed status.
        if (!response.IsSuccessStatusCode && !envelope.ContainsKey("error"))
            throw new InvalidDataException();
        if (after != null && envelope.TryGetPropertyValue("error", out var error) &&
            (error is not JsonObject failure || failure["code"]?.GetValue<int>() == null ||
                failure["message"]?.GetValue<string>() == null))
            throw new InvalidDataException();

        // Correlation precedes content validation. The after service still
        // decides on a sanitized error if a complete result fails decoding.
        if (after != null)
            after.Correlated = true;

        JsonObject? pending = null;
        if (envelope.ContainsKey("result"))
        {
            var result = envelope["result"] as JsonObject ?? throw new InvalidDataException();
            // Only an absent discriminator is an implicit legacy completion.
            var type = result.TryGetPropertyValue("resultType", out var discriminator)
                ? (string?)discriminator : "complete";
            if (type == "input_required")
            {
                // Ignore extension fields. A conflicting terminal result or
                // client-side answer cannot authorize another tool request.
                if (!dispatching || result.Any(p => p.Key is "content" or "structuredContent" or "isError" or "error" or "inputResponses") ||
                    result.ContainsKey("_meta") && result["_meta"] is not JsonObject ||
                    result.ContainsKey("requestState") && result["requestState"]?.GetValue<string>() == null ||
                    result.ContainsKey("inputRequests") && result["inputRequests"] is not JsonObject { Count: > 0 } ||
                    !result.ContainsKey("requestState") && !result.ContainsKey("inputRequests"))
                    throw new InvalidDataException();
                pending = result;
                // Terminate this SDK invocation. The gateway handles the captured
                // result instead of returning this placeholder to the caller.
                envelope["result"] = new JsonObject { ["content"] = new JsonArray() };
            }
            else if (type != "complete" || result.ContainsKey("requestState") || result.ContainsKey("inputRequests") ||
                result.ContainsKey("inputResponses") || dispatching && result["content"] is not JsonArray)
                throw new InvalidDataException();
            else
                after?.Validate(result);
        }
        envelope["id"] = sdkId;
        response.Content.Dispose();
        response.Content = Json(envelope);
        return pending;
    }
}

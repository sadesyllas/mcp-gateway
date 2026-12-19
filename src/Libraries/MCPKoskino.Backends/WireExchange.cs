using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCPKoskino.Backends;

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

    private static StringContent Json(JsonNode node) => new(node.ToJsonString(), Encoding.UTF8, "application/json");

    // SseParser ignores an incomplete trailing event. Require the blank
    // line terminating the final event, including on a clean transport EOF.
    private static bool CompleteEvent(MemoryStream body)
    {
        var bytes = body.GetBuffer().AsSpan(0, (int)body.Length);
        return bytes.EndsWith("\n\n"u8) || bytes.EndsWith("\n\r\n"u8) || bytes.EndsWith("\r\r"u8);
    }

    internal async Task<JsonObject?> ReceiveAsync(HttpResponseMessage response, Stream stream, CancellationToken ct)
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
                    if (((string?)message["method"])?.StartsWith("notifications/", StringComparison.Ordinal) == true &&
                        !message.ContainsKey("id") && !message.ContainsKey("result") && !message.ContainsKey("error"))
                        continue;
                    envelope = message;
                }
                break;
        }
        if (envelope == null || (string?)envelope["jsonrpc"] != "2.0" || !JsonNode.DeepEquals(request["id"], envelope["id"]) ||
            envelope.ContainsKey("method") || envelope.ContainsKey("error") == envelope.ContainsKey("result"))
            throw new InvalidDataException();

        JsonObject? pending = null;
        if (envelope.ContainsKey("result"))
        {
            var result = envelope["result"]!.AsObject();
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
        }
        envelope["id"] = sdkId;
        response.Content.Dispose();
        response.Content = Json(envelope);
        return pending;
    }
}

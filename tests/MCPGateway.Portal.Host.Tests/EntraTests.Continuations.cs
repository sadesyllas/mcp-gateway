using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    private const string More = """{"resultType":"input_required","requestState":"seeded-private"}""";

    [Fact]
    public async Task ContinuationRejectsUnsolicitedStateAndInvalidEnvelopes()
    {
        await using var target = new WireBackend();
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var key in new[] { "requestState", "inputResponses", "inputRequests" })
            Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search", edit: p =>
                p[key] = key == "requestState" ? "seeded-private" : new JsonObject()))["error"]);
        foreach (var discover in new[] { false, true })
            Assert.NotNull((await WireBackend.SendAsync(client, token, discover: discover,
                edit: p => p["requestState"] = "seeded-private"))["error"]);
        Assert.Empty(target.Messages);

        foreach (var result in new[]
        {
            """{"resultType":"input_required"}""",
            """{"resultType":"input_required","inputRequests":{}}""",
            """{"resultType":"input_required","requestState":false}""",
            """{"resultType":"input_required","requestState":null}""",
            """{"resultType":"input_required","requestState":"x","content":[]}""",
            """{"resultType":"input_required","requestState":"x","isError":true}""",
            """{"requestState":"x"}""",
            """{"resultType":"input_required","inputRequests":{"one":{"method":"roots/list"}}}""",
            """{"resultType":"input_required","inputRequests":{"one":{"method":"elicitation/create","params":{"message":"why","requestedSchema":{"type":"object","properties":{}}}}}}"""
        })
        {
            target.Reply = (m, _) => m.Method == "tools/call" ? result : null;
            var count = target.Calls.Count();
            Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search"))["error"]);
            Assert.Equal(count + 1, target.Calls.Count());
        }
    }

    [Theory]
    [InlineData("server/discover", false)]
    [InlineData("tools/list", false)]
    [InlineData("tools/call", true)]
    public async Task ContinuationRequiresModernBackendAndCall(string method, bool legacy)
    {
        await using var target = new WireBackend { Legacy = legacy, Reply = (m, _) => m.Method == method ? More : null };
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        Assert.NotNull((await WireBackend.SendAsync(client, Token(), "find__search"))["error"]);
        Assert.Equal(legacy ? 1 : 0, target.Calls.Count());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ContinuationNeverRepeatsAnAmbiguousOrFailedPost(int failAt)
    {
        graph.Edit("backends/search", f => f["limits"]!["operationTimeout"] = "2s");
        await using var target = new WireBackend { Reply = (m, n) => m.Method == "tools/call" && n < failAt ? More : null };
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var scenario in new[] { "wrong", "both", "duplicate", "protocol", "401", "403", "drop", "partial", "incomplete", "cancel", "timeout" })
        {
            target.Messages.Clear();
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            target.Intercept = async (m, http, n) =>
            {
                if (m.Method != "tools/call" || n != failAt)
                    return false;
                var id = m.Body["id"]!.ToJsonString();
                var body = $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{More}}}""";
                http.Response.ContentType = "application/json";
                switch (scenario)
                {
                    case "wrong": body = body.Replace(id, "12", StringComparison.Ordinal); break;
                    case "both": body = body.Insert(1, "\"error\":{},"); break;
                    case "duplicate": body = body.Replace("\"requestState\"", "\"requestState\":\"other\",\"requestState\"", StringComparison.Ordinal); break;
                    case "protocol": body = $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"seeded-private"}}"""; break;
                    case "401": case "403": http.Response.StatusCode = int.Parse(scenario); break;
                    case "drop": http.Abort(); return true;
                    case "partial": http.Response.ContentType = "text/event-stream"; body = $"data: {body}\n"; break;
                    case "incomplete": http.Response.ContentLength = body.Length + 4; break;
                    case "cancel": await caller.CancelAsync(); return true;
                    case "timeout": await Task.Delay(TimeSpan.FromSeconds(6), http.RequestAborted); break;
                }
                await http.Response.WriteAsync(body, http.RequestAborted);
                return true;
            };
            var send = WireBackend.SendAsync(client, token, "find__search", ct: caller.Token);
            if (scenario == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
            else
                Assert.True((await send)["error"] != null, scenario);
            Assert.Equal(failAt, target.Calls.Count());
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ContinuationDefaultRoundLimitIsInclusive(int required)
    {
        await using var target = new WireBackend { Reply = (m, n) => m.Method == "tools/call" && n <= required ? More : null };
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var response = await WireBackend.SendAsync(client, Token(), "find__search");
        Assert.Equal(5, target.Calls.Count());
        Assert.NotNull(response[required == 4 ? "result" : "error"]);
    }

    [Theory]
    [InlineData("server/discover", 0)]
    [InlineData("tools/list", 0)]
    [InlineData("tools/call", 1)]
    public async Task ContinuationRejectsUnknownDiscriminatorsAtEveryStage(string method, int initialPosts)
    {
        await using var target = new WireBackend();
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var round in new[] { 0, 1 })
            foreach (var type in new[] { "null", "false", "\"seeded-unknown\"", "\"complete\"" })
            {
                target.Messages.Clear();
                target.Reply = (m, count) =>
                {
                    if (m.Method == "tools/call" && count <= round)
                        return More;
                    if (m.Method != method || count != round + initialPosts)
                        return null;
                    var result = method switch
                    {
                        "server/discover" => JsonNode.Parse("""
                        {"serverInfo":{"name":"peer","version":"1"},"supportedVersions":["2026-07-28"],
                         "capabilities":{"tools":{}},"ttlMs":0,"cacheScope":"private"}
                        """)!,
                        "tools/list" => new JsonObject { ["tools"] = JsonNode.Parse(target.Tools) },
                        _ => new JsonObject { ["content"] = new JsonArray() }
                    };
                    result["resultType"] = JsonNode.Parse(type);
                    return result.ToJsonString();
                };
                var accepted = type == "\"complete\"";
                var response = await WireBackend.SendAsync(client, token, "find__search");
                Assert.NotNull(response[accepted ? "result" : "error"]);
                Assert.Equal(round + (accepted ? 1 : initialPosts), target.Calls.Count());
            }
    }

    [Fact]
    public async Task ContinuationIgnoresUnrelatedExtensionsButRejectsConflictingResults()
    {
        await using var target = new WireBackend();
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var key in new[] { "structuredContent", "error", "inputResponses", "x-queue-length" })
        {
            target.Messages.Clear();
            var step = JsonNode.Parse(More)!;
            step[key] = key == "x-queue-length" ? 100 : new JsonObject();
            target.Reply = (m, n) => m.Method == "tools/call" && n == 1 ? step.ToJsonString() : null;
            var response = await WireBackend.SendAsync(client, token, "find__search");
            if (key == "x-queue-length")
            {
                Assert.NotNull(response["result"]);
                Assert.Equal(2, target.Calls.Count());
                Assert.Equal("seeded-private", (string?)target.Calls.Last().Body["params"]!["requestState"]);
                Assert.DoesNotContain(key, target.Calls.Last().Body.ToJsonString());
                Assert.DoesNotContain(key, response.ToJsonString());
            }
            else
            {
                Assert.NotNull(response["error"]);
                Assert.Single(target.Calls);
            }
        }
    }

    [Fact]
    public async Task ContinuationSseRequiresValidNotificationsAndOneCompleteTerminalEvent()
    {
        await using var target = new WireBackend();
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var scenario in new[] { "missing", "version", "params", "id", "multiple", "unfinished", "comment", "progress" })
        {
            target.Messages.Clear();
            target.Intercept = async (m, http, n) =>
            {
                if (m.Method != "tools/call" || n != 1)
                    return false;
                var terminal = "data: " + new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = m.Body["id"]!.DeepClone(),
                    ["result"] = JsonNode.Parse(More)
                }.ToJsonString() + "\r\n\r\n";
                var notification = JsonNode.Parse("""
                    {"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":"step","progress":10}}
                    """)!.AsObject();
                switch (scenario)
                {
                    case "missing": notification.Remove("jsonrpc"); break;
                    case "version": notification["jsonrpc"] = "1.0"; break;
                    case "params": notification["params"] = 1; break;
                    case "id": notification["id"] = 1; break;
                }
                var stream = scenario switch
                {
                    "multiple" => terminal + terminal,
                    "unfinished" => terminal + "data: {}\n: keepalive\n",
                    "comment" => terminal + ": keepalive\n",
                    _ => $"data: {notification.ToJsonString()}\n\n{terminal}"
                };
                http.Response.ContentType = "text/event-stream";
                await http.Response.WriteAsync(stream, http.RequestAborted);
                return true;
            };
            var accepted = scenario is "comment" or "progress";
            var response = await WireBackend.SendAsync(client, token, "find__search");
            Assert.NotNull(response[accepted ? "result" : "error"]);
            Assert.Equal(accepted ? 2 : 1, target.Calls.Count());
        }
    }
}

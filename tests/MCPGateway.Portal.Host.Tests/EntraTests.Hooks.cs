using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HooksGateOnlyAuthorizedCallsAcrossBothProtocols(bool before, bool after)
    {
        WireBackend.Relay(graph);
        HookFixture.Enable(graph, before, after);
        foreach (var legacy in new[] { false, true })
        {
            await using var target = new WireBackend(https: true)
            {
                Legacy = legacy,
                Reply = (m, _) => m.Method == "tools/call" ? """
                    {"content":[{"type":"text","text":"found one","_meta":{"private":"block-marker"}}],
                    "structuredContent":{"count":1},"_meta":{"private":"result-marker"}}
                    """ : null
            };
            await using var portal = await StartBackend(target);
            using var client = BackendHttp(portal);
            var token = Token();
            await WireBackend.SendAsync(client, token, discover: true);
            await WireBackend.SendAsync(client, token, credential: "seeded-relay");
            foreach (var name in new[] { "find__new", "find__read" })
                Assert.NotNull((await WireBackend.SendAsync(client, token, name, "seeded-relay"))["error"]);
            await WireBackend.SendAsync(client, token, "find__search", "seeded-relay",
                change: r => r.Headers.Remove("Mcp-Param-Site"), expected: HttpStatusCode.BadRequest);
            Assert.Empty(target.Hooks);
            Assert.Empty(target.Calls);
            foreach (var stream in new[] { true, false })
            {
                target.Messages.Clear();
                target.EventStream = stream;
                var reply = await WireBackend.SendAsync(client, token, "find__search", "seeded-relay", legacy: legacy);
                Assert.Equal("found one", (string?)reply["result"]?["content"]?[0]?["text"]);
                Assert.Equal(1, (int)reply["result"]!["structuredContent"]!["count"]!);
                var call = Assert.Single(target.Calls);
                Assert.Equal("Bearer seeded-relay", call.Headers["Authorization"]);
                string[] expected = [.. before ? new[] { HookFixture.Before } : [], "/mcp", .. after ? new[] { HookFixture.After } : []];
                Assert.Equal(expected, target.Messages.Where(m => m.Method is "tools/call" or "hook").Select(m => m.Path));
                foreach (var hook in target.Hooks)
                    HookFixture.Check(hook, call, hook.Path == HookFixture.After ? HookFixture.Success : null);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HookRefusalsFailClosedWithoutRetry(bool before)
    {
        HookFixture.Enable(graph);
        await using var target = new WireBackend(https: true);
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        (int Status, string Body)[] replies =
        [
            (200, HookFixture.Deny), (403, HookFixture.Deny), (503, "seeded-diagnostic"), (400, HookFixture.Allow),
            (307, HookFixture.Allow), (204, ""), (200, "{}"), (200, "["), (200, "null"), (200, "[]"),
            (200, """{"success":false}"""), (200, """{"success":"true"}"""), (200, """{"success":1}"""),
            (200, """{"success":false,"success":true}"""), (200, """{"success":true,"message":1}"""),
            (200, """{"success":true,"message":"a","message":"b"}"""), (200, """{"success":true,"args":{}}"""),
            (200, """{"success":false,"message":"  "}"""), (200, """{"success":false,"message":"bad\nseeded-line"}"""),
            (200, """{"success":false,"message":"<seeded-html>"}"""), (200, """{"success":false,"message":"https://seeded-url"}"""),
            (200, HookFixture.Deny.Replace("Export", new string('A', 257), StringComparison.Ordinal)),
            (200, HookFixture.Allow.PadRight(8193)), (200, "truncated"), (200, "drop")
        ];
        foreach (var (status, body) in replies)
        {
            target.Messages.Clear();
            target.Intercept = async (m, http, _) =>
            {
                if (m.Path != (before ? HookFixture.Before : HookFixture.After))
                    return false;
                http.Response.StatusCode = status;
                http.Response.Headers.Location = "/seeded-redirect";
                if (body == "drop")
                    http.Abort();
                else if (body == "truncated")
                {
                    http.Response.ContentLength = 100;
                    await http.Response.WriteAsync(HookFixture.Allow, http.RequestAborted);
                }
                else if (status != 204)
                    await http.Response.WriteAsync(body, http.RequestAborted);
                return true;
            };
            var reply = await WireBackend.SendAsync(client, token, "find__search");
            HookFixture.Error(reply, before, body == HookFixture.Deny);
            Assert.Equal(before ? 0 : 1, target.Calls.Count());
            Assert.Equal(before ? [HookFixture.Before] : new[] { HookFixture.Before, HookFixture.After }, target.Hooks.Select(h => h.Path));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task HookStallsRespectCancellationAndDeadlineAndLeaveOtherBackendsAvailable(bool before, bool cancel)
    {
        AddBackend("other", "other", "search");
        HookFixture.Enable(graph);
        graph.Edit("backends/search", f => f["limits"]!["operationTimeout"] = cancel ? "6s" : "2s");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new WireBackend(https: true);
        target.Intercept = async (m, http, _) =>
        {
            if (m.Path != (before ? HookFixture.Before : HookFixture.After))
                return false;
            using var registration = http.RequestAborted.Register(() => target.Cancelled.TrySetResult());
            waiting.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), http.RequestAborted);
            return true;
        };
        await using var portal = await StartCatalog(target, "search", "other");
        using var client = BackendHttp(portal);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var pending = WireBackend.SendAsync(client, Token(), "find__search", ct: caller.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3), Cancellation);
        Assert.NotNull((await WireBackend.SendAsync(client, Token(), "other__search"))["result"]);
        Assert.False(pending.IsCompleted);
        if (cancel)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
            HookFixture.Error(await pending, before, false);
        await target.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), Cancellation);
        Assert.Equal(before ? 1 : 2, target.Calls.Count());
        Assert.Equal(before ? 1 : 2, target.Hooks.Count());
    }

    [Fact]
    public async Task HookTransportGuardsResolvedAddressesEvenWithPrivateAccess()
    {
        graph.Edit("backends/search", b =>
        {
            b["allowPrivate"] = true;
            b["hooks"] = new JsonObject { ["after"] = "https://localhost/check" };
        });
        graph.Edit("portals/east", p => p["backends"] = ExampleGraph.Mappings("search"));
        await using var portal = Create();
        using var client = portal.Services.GetRequiredService<IHttpClientFactory>().CreateClient("Hooks:search");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://localhost/check", Cancellation));
        Assert.Contains("Untrusted destination address.", error.ToString());
    }

    [Fact]
    public async Task HookPairingIsIndependentOfClientIdAndDestination()
    {
        AddBackend("alpha", "a", "search");
        HookFixture.Enable(graph);
        HookFixture.Enable(graph, id: "alpha");
        graph.Edit("entra/west", p => p["apiAudiences"] = new JsonArray(Api));
        await using var target = new WireBackend(https: true);
        await using var portal = await StartCatalog(target, "search", "alpha");
        using var east = BackendHttp(portal);
        using var west = BackendHttp(portal);
        west.DefaultRequestHeaders.Host = "west.example.org";
        var token = Token();
        var replies = await Task.WhenAll(WireBackend.SendAsync(east, token, "find__search"),
            WireBackend.SendAsync(west, token, "find__search"), WireBackend.SendAsync(east, token, "a__search"));
        Assert.All(replies, reply => Assert.NotNull(reply["result"]));
        Assert.Equal(3, target.Calls.Count());
        Assert.Equal(6, target.Hooks.Count());
        Assert.Equal(3, target.Calls.Select(c => c.Body["id"]!.ToString()).Distinct().Count());
        var pairs = new HashSet<(string, string)>();
        foreach (var call in target.Calls)
        {
            var id = call.Headers["Authorization"] == "Bearer seeded-alpha" ? "alpha" : "search";
            var pair = target.Hooks.Where(h => JsonNode.DeepEquals(h.Body["id"], call.Body["id"])).ToArray();
            Assert.Equal(2, pair.Length);
            var owner = (string)pair[0].Body["portalId"]!;
            Assert.True(pairs.Add((owner, id)));
            HookFixture.Check(pair[0], call, null, owner, id);
            HookFixture.Check(pair[1], call, HookFixture.Success, owner, id);
        }
        Assert.True(pairs.SetEquals([("east", "alpha"), ("east", "search"), ("west", "search")]));
    }

    [Fact]
    public async Task HookAfterSeesSanitizedErrorsOnlyForCompleteCorrelatedResponses()
    {
        HookFixture.Enable(graph);
        await using var target = new WireBackend(https: true)
        {
            Reply = (m, _) => m.Method == "tools/call" ? """
                {"isError":true,"content":[{"type":"text","text":"seeded-error"}],"structuredContent":{"detail":"seeded-detail"}}
                """ : null
        };
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var scenario in new[] { "tool", "protocol", "drop", "truncated", "wrong", "refused", "bare", "invalid", "misleading" })
        {
            target.Messages.Clear();
            target.Intercept = async (m, http, _) =>
            {
                if (m.Method != "tools/call" || scenario == "tool")
                    return false;
                if (scenario == "drop")
                {
                    http.Abort();
                    return true;
                }
                if (scenario is "refused" or "bare" or "invalid" or "misleading")
                    http.Response.StatusCode = 403;
                var id = scenario == "wrong" ? "13" : m.Body["id"]!.ToJsonString();
                if (scenario == "truncated")
                    http.Response.ContentLength = 1000;
                http.Response.ContentType = "application/json";
                var body = $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"seeded-detail"}}""";
                body = scenario switch
                {
                    "bare" => "seeded-failure",
                    "invalid" => $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{}}""",
                    "misleading" => $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{HookFixture.Success}}}""",
                    _ => body
                };
                await http.Response.WriteAsync(body, http.RequestAborted);
                return true;
            };
            var result = await WireBackend.SendAsync(client, token, "find__search");
            Assert.Equal("Backend operation failed.", (string?)result["error"]!["message"]);
            var call = Assert.Single(target.Calls);
            HookFixture.Check(target.Hooks.First(), call, null);
            if (scenario is "tool" or "protocol" or "refused")
                HookFixture.Check(Assert.Single(target.Hooks.Skip(1)), call, """{"isError":true}""");
            else
                Assert.Single(target.Hooks);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HookAfterRejectsMalformedAndSamplingContentOnce(bool legacy)
    {
        HookFixture.Enable(graph, before: false);
        await using var target = new WireBackend(https: true) { Legacy = legacy };
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        string[] invalid =
        [
            "null",
            """{"type":"tool_result","toolUseId":"one","content":[{"type":"text","text":"x","_meta":{"id":"nested"}}]}""",
            """{"type":"tool_use","id":"one","name":"read","input":{}}""",
            """{"type":"text","text":null}""",
            """{"type":"audio","mimeType":"audio/wav"}""",
            """{"type":"image","data":"YQ==","mimeType":false}""",
            """{"type":"resource","resource":null}""",
            """{"type":"resource","resource":{"uri":"file:///a"}}""",
            """{"type":"resource_link","name":"a"}"""
        ];
        await using (var portal = await StartBackend(target, receiver.Endpoint))
        {
            using var client = BackendHttp(portal);
            var token = Token();
            foreach (var block in invalid)
            {
                target.Reply = (m, _) => m.Method == "tools/call" ? $$$"""
                    {"content":[{{{block}}}],"structuredContent":{"private":"discard"}}
                    """ : null;
                foreach (var veto in new[] { false, true })
                {
                    target.EventStream = veto;
                    target.Messages.Clear();
                    target.Intercept = async (m, http, _) =>
                    {
                        if (!veto || m.Method != "hook")
                            return false;
                        await http.Response.WriteAsync(HookFixture.Deny, http.RequestAborted);
                        return true;
                    };
                    var reply = await WireBackend.SendAsync(client, token, "find__search", legacy: legacy);
                    HookFixture.Check(Assert.Single(target.Hooks), Assert.Single(target.Calls), """{"isError":true}""");
                    if (veto)
                        HookFixture.Error(reply, false, true);
                    else
                        Assert.Equal("Backend operation failed.", (string?)reply["error"]!["message"]);
                }
            }
        }
        HookFixture.Signals(receiver, "AfterHook", "Success", "Rejected");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HookAfterPreservesSupportedContentAndNegotiatedStructuredOutput(bool legacy)
    {
        HookFixture.Enable(graph, before: false);
        await using var target = new WireBackend(https: true) { Legacy = legacy };
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        var token = Token();
        var result = JsonNode.Parse("""
            {"content":[{"type":"text","text":"hello"},{"type":"image","data":"YQ==","mimeType":"image/png"},
            {"type":"audio","data":"Yg==","mimeType":"audio/wav"},{"type":"resource_link","name":"a","uri":"file:///a"},
            {"type":"resource","resource":{"uri":"file:///a","text":"hello"}},
            {"type":"resource","resource":{"uri":"file:///b","blob":"YQ=="}}]}
            """)!.AsObject();
        foreach (var json in new[] { null, """{"_meta":{"business":1}}""", "null", "[1,2]", "42", "true", "\"value\"" })
        {
            target.Messages.Clear();
            if (json != null)
                result["structuredContent"] = JsonNode.Parse(json);
            var wire = result.DeepClone();
            foreach (var block in wire["content"]!.AsArray())
            {
                block!["_meta"] = new JsonObject { ["private"] = "block" };
                if (block["resource"] is JsonObject resource)
                    resource["_meta"] = new JsonObject { ["private"] = "resource" };
            }
            target.Reply = (m, _) => m.Method == "tools/call" ? wire.ToJsonString() : null;
            var reply = await WireBackend.SendAsync(client, token, "find__search", legacy: legacy);
            var valid = !legacy || json == null || result["structuredContent"] is JsonObject;
            HookFixture.Check(Assert.Single(target.Hooks), Assert.Single(target.Calls),
                valid ? result.ToJsonString() : """{"isError":true}""");
            if (valid)
            {
                Assert.True(JsonNode.DeepEquals(wire["content"], reply["result"]!["content"]));
                Assert.True(JsonNode.DeepEquals(result["structuredContent"], reply["result"]!["structuredContent"]));
            }
            else
                Assert.Equal("Backend operation failed.", (string?)reply["error"]!["message"]);
        }
    }

    [Fact]
    public async Task HookBudgetAppliesAcrossImmediateContinuationRounds()
    {
        HookFixture.Enable(graph);
        graph.Edit("backends/search", f => f["limits"]!["maxTotalResponseSize"] = "14000B");
        await using var target = new WireBackend(https: true)
        {
            Reply = (m, _) => m.Method == "tools/call" ? More : null,
            Intercept = async (m, http, _) =>
            {
                if (m.Method != "hook")
                    return false;
                await http.Response.WriteAsync(HookFixture.Allow.PadRight(4500), http.RequestAborted);
                return true;
            }
        };
        await using var portal = await StartBackend(target);
        using var client = BackendHttp(portal);
        HookFixture.Error(await WireBackend.SendAsync(client, Token(), "find__search"), true, false);
        Assert.Single(target.Calls);
        Assert.Equal(3, target.Hooks.Count());
    }

    [Fact]
    public async Task HookSignalsExcludePayloadsEndpointsCredentialsAndDiagnostics()
    {
        WireBackend.Relay(graph);
        HookFixture.Enable(graph);
        await using var target = new WireBackend(https: true);
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        var token = Token();
        var output = Console.Out;
        var errors = Console.Error;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            Console.SetError(capture);
            await using var portal = await StartBackend(target, receiver.Endpoint);
            using var client = BackendHttp(portal);
            foreach (var stage in new[] { "", HookFixture.Before, HookFixture.After })
            {
                target.Intercept = async (m, http, _) =>
                {
                    if (m.Path != stage)
                        return false;
                    await http.Response.WriteAsync(HookFixture.Deny, http.RequestAborted);
                    return true;
                };
                var result = await WireBackend.SendAsync(client, token, "find__search", "seeded-relay");
                Assert.NotNull(result[stage == "" ? "result" : "error"]);
            }
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }
        foreach (var text in new[] { receiver.Raw, capture.ToString() })
            foreach (var marker in new[] { "seeded-", "policy.example.org", "release.example.org", token, "found one", "Export is restricted." })
                Assert.DoesNotContain(marker, text);
        foreach (var name in new[] { "BeforeHook", "AfterHook" })
            HookFixture.Signals(receiver, name, "Success", "Rejected");
    }
}

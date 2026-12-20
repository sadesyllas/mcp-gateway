using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    private async Task<WebApplication> StartBackend(WireBackend backend, string endpoint = "")
    {
        graph.Edit("portals/east", p => p["backends"] = new JsonArray("search", "issues"));
        var portal = Create("--OTEL_EXPORTER_OTLP_ENDPOINT", endpoint);
        await backend.StartAsync();
        backend.Attach(portal);
        await portal.StartAsync(Cancellation);
        return portal;
    }

    private static HttpClient BackendHttp(WebApplication portal)
    {
        var client = new HttpClient { BaseAddress = new Uri(Assert.Single(portal.Urls)), Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.Host = "east.example.org";
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return client;
    }

    [Fact]
    public async Task BackendFixedCredentialAndExactToolPolicyApplyBeforeDispatch()
    {
        await using var backend = new WireBackend();
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token(application: true);
        var list = await WireBackend.SendAsync(client, token);
        var tool = Assert.Single(list["result"]!["tools"]!.AsArray());
        Assert.Equal("find__search", (string?)tool!["name"]);
        Assert.Equal("Search records", (string?)tool["description"]);
        Assert.True((bool)tool["annotations"]!["readOnlyHint"]!);
        Assert.Equal("integer", (string?)tool["outputSchema"]!["properties"]!["count"]!["type"]);
        Assert.Equal("Site", (string?)tool["inputSchema"]!["properties"]!["site"]!["x-mcp-header"]);
        var count = backend.Messages.Count;
        foreach (var name in new[] { "issue__get_issue", "find__new", "find__Search", "find__delete", "search" })
            Assert.NotNull((await WireBackend.SendAsync(client, token, name))["error"]);
        Assert.Equal(count, backend.Messages.Count);
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__read"))["error"]);
        Assert.Empty(backend.Calls);
        var result = (await WireBackend.SendAsync(client, token, "find__search"))["result"]!;
        Assert.Equal(1, (int)result["structuredContent"]!["count"]!);
        Assert.Equal("found one", (string?)result["content"]![0]!["text"]);
        var call = Assert.Single(backend.Calls);
        Assert.Equal("search", (string?)call.Body["params"]!["name"]);
        Assert.Equal("seeded-query", (string?)call.Body["params"]!["arguments"]!["q"]);
        Assert.Equal("search", call.Headers["MCP-Name"]);
        Assert.Equal("north", call.Headers["Mcp-Param-Site"]);
        Assert.All(backend.Messages, message =>
        {
            Assert.Equal("search.example.org", message.Host);
            Assert.Equal("/mcp", message.Path);
            Assert.Equal("Bearer seeded-credential", message.Headers["Authorization"]);
            Assert.Equal("public", message.Headers["X-Workspace"]);
            Assert.Equal(message.Method, message.Headers["MCP-Method"]);
            Assert.DoesNotContain("seeded-client", message.Body.ToString());
            foreach (var key in new[] { "Cookie", "X-Unmapped", "X-Forwarded-Proto", "traceparent", "baggage" })
                Assert.False(message.Headers.ContainsKey(key), key);
        });
    }

    [Fact]
    public async Task BackendRejectsAmbiguousAndMaliciousFieldsBeforeAnyNetworkTraffic()
    {
        WireBackend.Relay(graph);
        await using var backend = new WireBackend();
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token();
        foreach (var value in new[] { null, "", "   ", "a,b", "a\tb", new string('x', 8192 - 6) })
        {
            var list = await WireBackend.SendAsync(client, token, credential: value);
            Assert.Empty(list["result"]!["tools"]!.AsArray());
            Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search", value))["error"]);
        }
        foreach (var header in new[] { "X-Backend-Token", "X-Workspace", "Connection" })
        {
            var list = await WireBackend.SendAsync(client, token, credential: "seeded-value", workspace: "workspace",
                change: r => r.Headers.TryAddWithoutValidation(header, "X-Backend-Token"));
            Assert.Empty(list["result"]!["tools"]!.AsArray());
        }
        Assert.Empty(backend.Messages);
    }

    [Fact]
    public async Task BackendConcurrentCallersNeverInheritEachOthersHeaders()
    {
        WireBackend.Relay(graph);
        await using var backend = new WireBackend();
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var tokens = new[] { Token(), Token(application: true) };
        await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
        {
            var result = await WireBackend.SendAsync(client, tokens[i % 2], "find__search",
                $"seeded-token-{i}", i % 2 == 0 ? $"seeded-site-{i}" : null);
            Assert.NotNull(result["result"]);
        }));
        Assert.Equal(10, backend.Calls.Count());
        for (var i = 0; i < 10; i++)
        {
            var group = backend.Messages.Where(m => m.Headers["Authorization"] == $"Bearer seeded-token-{i}");
            Assert.Equal(["server/discover", "tools/list", "tools/call"], group.Select(m => m.Method));
            Assert.All(group, m =>
            {
                Assert.Equal(i % 2 == 0 ? $"seeded-site-{i}" : null, m.Headers.GetValueOrDefault("X-Site"));
                Assert.False(m.Headers.ContainsKey("X-Workspace"));
                Assert.False(m.Headers.ContainsKey("X-Backend-Token"));
                Assert.Equal("read,only", m.Headers["X-Mode"]);
            });
        }
        var missing = await WireBackend.SendAsync(client, tokens[0], "find__search");
        Assert.NotNull(missing["error"]);
        Assert.Equal(30, backend.Messages.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(307)]
    [InlineData(503)]
    public async Task BackendRefusalsAndRedirectsNeverLeakOrReplay(int status)
    {
        await using var backend = new WireBackend { Status = status };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token();
        var result = await WireBackend.SendAsync(client, token, "find__search");
        Assert.NotNull(result["error"]);
        Assert.Single(backend.Calls);
        backend.FailOn = "tools/list";
        var list = await WireBackend.SendAsync(client, token);
        if (status is 401 or 403)
            Assert.Empty(list["result"]!["tools"]!.AsArray());
        else
            Assert.NotNull(list["error"]);
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search"))["error"]);
        Assert.Single(backend.Calls);
        Assert.All(backend.Messages, m => Assert.Equal("/mcp", m.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackendTimeoutAndCancellationAbortDispatchedCallWithoutReplay(bool cancel)
    {
        graph.Edit("backends/search", f => f["settings"]!["timeout"] = cancel ? "00:00:06" : "00:00:01");
        await using var backend = new WireBackend { Stall = true };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var pending = WireBackend.SendAsync(client, Token(), "find__search", ct: caller.Token);
        await backend.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(3), Cancellation);
        if (cancel)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
            Assert.NotNull((await pending.WaitAsync(TimeSpan.FromSeconds(3), Cancellation))["error"]);
        await backend.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), Cancellation);
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task BackendAddressChecksApplyDuringConnectionEvenWhenPrivateAllowed()
    {
        using var transport = Configuration.GuardedTransport.Create(allowPrivate: true);
        using var client = new HttpClient(transport);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://localhost/", Cancellation));
        Assert.Contains("Untrusted destination address.", ex.ToString());
    }

    [Fact]
    public async Task BackendTelemetryContainsOutcomesWithoutHeadersPayloadsOrProviderDetails()
    {
        WireBackend.Relay(graph);
        await using var backend = new WireBackend();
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
            await using var portal = await StartBackend(backend, receiver.Endpoint);
            using var client = BackendHttp(portal);
            foreach (var status in new[] { 0, 401 })
            {
                backend.Status = status;
                var result = await WireBackend.SendAsync(client, token, "find__search", "seeded-relay");
                Assert.NotNull(result[status == 0 ? "result" : "error"]);
            }
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }

        Assert.Contains("Warning: east/search enables nonstandard opaqueHeaderRelay", capture.ToString());
        foreach (var text in new[] { receiver.Raw, capture.ToString() })
        {
            Assert.Contains("BackendDiscovery", text);
            Assert.Contains("BackendCall", text);
            Assert.DoesNotContain("seeded-", text);
            Assert.DoesNotContain(token, text);
            Assert.DoesNotContain("search.example.org", text);
            Assert.DoesNotContain("found one", text);
        }
    }

    [Theory]
    [InlineData("""{"type":"array"}""", true)]
    [InlineData("""{"type":"object","required":"name"}""", false)]
    [InlineData("""{"type":"object","properties":{"id":{"type":"integer","x-mcp-header":"invalid field"}}}""", false)]
    public async Task BackendInvalidSchemaOrHeaderAnnotationNeverDispatches(string schema, bool invalidPage)
    {
        await using var backend = new WireBackend { Tools = "[{\"name\":\"search\",\"inputSchema\":" + schema + "}]" };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token();
        var list = await WireBackend.SendAsync(client, token);
        // The typed SDK cannot decode a page containing a non-object input schema.
        if (invalidPage)
            Assert.Contains("Retry listing", (string?)list["error"]!["message"]);
        else
            Assert.Empty(list["result"]!["tools"]!.AsArray());
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search"))["error"]);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task BackendStreamableEventsCarryOneStructuredCallResult()
    {
        await using var backend = new WireBackend { EventStream = true };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var result = await WireBackend.SendAsync(client, Token(), "find__search");
        Assert.Equal(1, (int)result["result"]!["structuredContent"]!["count"]!);
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task BackendPreservesValidNonObjectOutputSchemas()
    {
        await using var backend = new WireBackend
        {
            Tools = """
                [{"name":"search","inputSchema":{"type":"object"},"outputSchema":{"type":"array"}},
                 {"name":"read","inputSchema":{"type":"object"},"outputSchema":true}]
                """
        };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var list = await WireBackend.SendAsync(client, Token());
        var tools = list["result"]!["tools"]!.AsArray();
        Assert.True((bool)tools[0]!["outputSchema"]!);
        Assert.Equal("array", (string?)tools[1]!["outputSchema"]!["type"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinuationStateAloneUsesFreshCorrelatedExchange(bool eventStream)
    {
        await using var backend = new WireBackend
        {
            EventStream = eventStream,
            Reply = (m, n) => m.Method == "tools/call" && n < 3
                ? $$"""{"resultType":"input_required","requestState":"seeded-private-{{n}} ⚙ "}""" : null
        };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var response = await WireBackend.SendAsync(client, Token(), "find__search", legacy: eventStream);
        var calls = backend.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(3, calls.Select(c => c.Body["id"]!.ToString()).Distinct().Count());
        Assert.Null(calls[0].Body["params"]!["requestState"]);
        Assert.Equal("seeded-private-1 ⚙ ", (string?)calls[1].Body["params"]!["requestState"]);
        Assert.Equal("seeded-private-2 ⚙ ", (string?)calls[2].Body["params"]!["requestState"]);
        Assert.All(calls, c =>
        {
            var args = c.Body["params"]!;
            Assert.Null(args["inputResponses"]);
            Assert.Equal("search", (string?)args["name"]);
            Assert.Equal("seeded-query", (string?)args["arguments"]!["q"]);
            Assert.NotNull(args["_meta"]!["io.modelcontextprotocol/clientInfo"]);
            Assert.Equal("2026-07-28", (string?)args["_meta"]!["io.modelcontextprotocol/protocolVersion"]);
            Assert.Null(args["_meta"]!["io.modelcontextprotocol/clientCapabilities"]!["elicitation"]);
            Assert.Equal("north", c.Headers["Mcp-Param-Site"]);
            Assert.Equal("Bearer seeded-credential", c.Headers["Authorization"]);
        });
        Assert.Equal(1, (int)response["result"]!["structuredContent"]!["count"]!);
    }
}

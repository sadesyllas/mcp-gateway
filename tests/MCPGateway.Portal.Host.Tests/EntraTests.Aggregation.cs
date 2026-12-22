using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    private static string[] Names(JsonNode response) =>
        response["result"]!["tools"]!.AsArray().Select(tool => (string)tool!["name"]!).ToArray();

    private void AddBackend(string id, string code, params string[] allowed)
    {
        File.Copy(Path.Combine(graph.Root, "backends/search.json"), Path.Combine(graph.Root, $"backends/{id}.json"));
        File.WriteAllText(Path.Combine(graph.Secrets, id), "Bearer seeded-" + id);
        graph.Edit("backends/" + id, f =>
        {
            f["code"] = code;
            f["auth"]!["headers"]![0]!["secretFile"] = id;
            f["tools"]!["allow"] = JsonSerializer.SerializeToNode(allowed);
        });
    }

    private async Task<WebApplication> StartCatalog(WireBackend target, params string[] ids)
    {
        graph.Edit("portals/east", p => p["backends"] = ExampleGraph.Mappings(ids));
        await target.StartAsync();
        var portal = Create();
        foreach (var id in ids)
            target.Attach(portal, id);
        await portal.StartAsync(Cancellation);
        return portal;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogSharedEndpointIsolatesCredentialsAndPolicyAcrossPortals(bool reverse)
    {
        AddBackend("alpha", "a", "search");
        AddBackend("beta", "b", "search", "read");
        graph.Edit("portals/west", p =>
        {
            p["backends"] = ExampleGraph.Mappings("alpha");
            p["entra"] = "east";
        });
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read", "Search", "new") };
        await using var portal = await StartCatalog(target, reverse ? ["beta", "alpha"] : ["alpha", "beta"]);
        using var east = BackendHttp(portal);
        using var west = BackendHttp(portal);
        west.DefaultRequestHeaders.Host = "west.example.org";
        var token = Token(application: reverse);

        foreach (var (client, name, credential) in new[]
        {
            (east, "a__search", "alpha"), (east, "b__search", "beta"), (east, "b__read", "beta"), (west, "a__search", "alpha")
        })
        {
            target.Messages.Clear();
            Assert.NotNull((await WireBackend.SendAsync(client, token, name))["result"]);
            Assert.Equal(["server/discover", "tools/list", "tools/call"], target.Messages.Select(m => m.Method));
            Assert.All(target.Messages, m =>
            {
                Assert.Equal("search.example.org", m.Host);
                Assert.Equal("/mcp", m.Path);
                Assert.Equal("Bearer seeded-" + credential, m.Headers["Authorization"]);
            });
            var call = Assert.Single(target.Calls);
            Assert.Equal(name[(name.IndexOf("__", StringComparison.Ordinal) + 2)..], (string?)call.Body["params"]!["name"]);
            Assert.Equal(name[(name.IndexOf("__", StringComparison.Ordinal) + 2)..], call.Headers["MCP-Name"]);
            Assert.False(call.Headers.ContainsKey("Mcp-Param-Site"));
        }

        target.Messages.Clear();
        Assert.Equal(["a__search", "b__read", "b__search"], Names(await WireBackend.SendAsync(east, token)));
        foreach (var method in new[] { "server/discover", "tools/list" })
            Assert.Equal(["Bearer seeded-alpha", "Bearer seeded-beta"],
                target.Messages.Where(m => m.Method == method).Select(m => m.Headers["Authorization"]).Order());
        target.Messages.Clear();
        Assert.Equal(["a__search"], Names(await WireBackend.SendAsync(west, token)));
        Assert.All(target.Messages, m => Assert.Equal("Bearer seeded-alpha", m.Headers["Authorization"]));

        target.Messages.Clear();
        foreach (var name in new[] { "a__read", "a__Search", "a__new", "b__read", "b__search", "b__new" })
            Assert.NotNull((await WireBackend.SendAsync(west, token, name))["error"]);
        Assert.NotNull((await WireBackend.SendAsync(east, token, "a__read"))["error"]);
        Assert.Empty(target.Messages);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task MappingDirectCallsAndDiscoveryUseTheSamePortalFilter(bool relay, bool workload)
    {
        if (relay)
            WireBackend.Relay(graph);
        graph.Edit("portals/east", p => p["backends"] = JsonNode.Parse("""[{"name":"search","tools":{"allow":["read","search","new"],"deny":["read"]}}]"""));
        graph.Edit("portals/west", p =>
        {
            p["entra"] = "east";
            p["backends"] = JsonNode.Parse("""[{"name":"search","tools":{"allow":["read"]}}]""");
        });
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read", "new") };
        await target.StartAsync();
        await using var portal = Create();
        target.Attach(portal);
        await portal.StartAsync(Cancellation);
        using var client = BackendHttp(portal);
        var token = Token(application: workload);
        foreach (var (host, name, other) in new[] { ("east", "find__search", "read"), ("west", "find__read", "search") })
        {
            client.DefaultRequestHeaders.Host = host + ".example.org";
            target.Messages.Clear();
            foreach (var denied in new[] { name[..6] + other, name[..6] + "new", "removed__search", host == "east" ? "y__read" : "x__search" })
                Assert.NotNull((await WireBackend.SendAsync(client, token, denied, "seeded-relay"))["error"]);
            Assert.Empty(target.Messages);
            Assert.NotNull((await WireBackend.SendAsync(client, token, name, "seeded-relay", arguments: new()))["result"]);
            Assert.Equal([name], Names(await WireBackend.SendAsync(client, token, credential: "seeded-relay")));
            Assert.Equal(["server/discover", "tools/list", "tools/call", "server/discover", "tools/list"], target.Messages.Select(m => m.Method));
            Assert.All(target.Messages, m =>
            {
                Assert.Equal(relay ? "Bearer seeded-relay" : "Bearer seeded-credential", m.Headers["Authorization"]);
                Assert.False(m.Headers.ContainsKey("X-Backend-Token"));
            });
            var call = Assert.Single(target.Calls);
            Assert.Equal(name[(name.IndexOf("__", StringComparison.Ordinal) + 2)..], call.Headers["MCP-Name"]);
            Assert.Equal(name[(name.IndexOf("__", StringComparison.Ordinal) + 2)..], (string?)call.Body["params"]!["name"]);
        }
    }

    [Fact]
    public async Task CatalogDiscoveryHasFourSlotsAndDoesNotWaitForOneSourceBeforeStartingAnother()
    {
        string[] ids = ["one", "two", "three", "four", "five"];
        foreach (var id in ids)
            AddBackend(id, id, "read");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var target = new WireBackend
        {
            Page = async (_, ct) =>
            {
                if (Interlocked.Increment(ref count) == 4)
                    started.TrySetResult();
                await gate.Task.WaitAsync(ct);
                return """{"tools":[{"name":"read","inputSchema":{"type":"object"}}]}""";
            }
        };
        await using var portal = await StartCatalog(target, ids);
        using var client = BackendHttp(portal);
        var listing = WireBackend.SendAsync(client, Token());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4), Cancellation);
        Assert.Equal(4, target.Messages.Count(m => m.Method == "server/discover"));
        gate.TrySetResult();
        Assert.Equal(5, Names(await listing).Length);
        Assert.Equal(5, count);
    }

    [Theory]
    [InlineData("stall")]
    [InlineData("loop")]
    [InlineData("maxPages")]
    [InlineData("maxTotalResponseSize")]
    [InlineData("maxTools")]
    public async Task CatalogPartialFailureIsIsolatedAndCannotBeCalled(string failure)
    {
        AddBackend("bad", "x", "search");
        graph.Edit("backends/bad", f =>
        {
            if (failure.StartsWith("max", StringComparison.Ordinal))
                f["limits"]![failure] = failure == "maxTotalResponseSize" ? "512B" : 1;
            f["limits"]!["operationTimeout"] = "1s";
        });
        await using var target = new WireBackend
        {
            Page = async (message, ct) =>
            {
                var page = """{"tools":[{"name":"search","inputSchema":{"type":"object"}}]}""";
                if (message.Headers["Authorization"] != "Bearer seeded-bad")
                    return page;
                if (failure == "stall")
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return failure switch
                {
                    "maxTools" => "{\"tools\":" + WireBackend.ToolData("search", "unknown") + "}",
                    "maxTotalResponseSize" => "{\"tools\":" + WireBackend.ToolData("search", new string('x', 1024)) + "}",
                    _ => page[..^1] + ",\"nextCursor\":\"seeded-loop\"}"
                };
            }
        };
        await using var portal = await StartCatalog(target, "bad", "search");
        using var client = BackendHttp(portal);
        var token = Token();
        Assert.Equal(["find__search"], Names(await WireBackend.SendAsync(client, token)));
        Assert.NotNull((await WireBackend.SendAsync(client, token, "x__search"))["error"]);
        Assert.Empty(target.Calls);
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search"))["result"]);
        Assert.Single(target.Calls);
        if (failure == "loop")
            Assert.Equal(4, target.Messages.Count(m => m.Method == "tools/list" && m.Headers["Authorization"] == "Bearer seeded-bad"));
    }

    [Fact]
    public async Task CatalogDistinguishesSuccessfulEmptyDiscoveryFromOutage()
    {
        AddBackend("second", "s", "search");
        await using var target = new WireBackend { Tools = "[]" };
        await using var portal = await StartCatalog(target, "search", "second");
        using var client = BackendHttp(portal);
        var token = Token();
        Assert.Empty(Names(await WireBackend.SendAsync(client, token)));
        target.FailOn = "tools/list";
        target.Status = 503;
        Assert.Contains("Retry listing", (string?)((await WireBackend.SendAsync(client, token))["error"]!["message"]));
        target.Status = 403;
        Assert.Empty(Names(await WireBackend.SendAsync(client, token)));
        Assert.Empty(target.Calls);
    }

    [Fact]
    public async Task CatalogNewClientCanCallAnOlderBackend()
    {
        await using var target = new WireBackend { Legacy = true };
        await using var portal = await StartCatalog(target, "search");
        using var client = BackendHttp(portal);
        var result = await WireBackend.SendAsync(client, Token(), "find__search");
        Assert.NotNull(result["result"]);
        Assert.Contains(target.Messages, m => m.Method == "initialize");
        var call = Assert.Single(target.Calls);
        Assert.Equal("search", (string?)call.Body["params"]!["name"]);
        Assert.Equal("2025-11-25", call.Headers["MCP-Protocol-Version"]);
        Assert.Equal("search", call.Headers["MCP-Name"]);
        Assert.Equal("north", call.Headers["Mcp-Param-Site"]);
    }
}

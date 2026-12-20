using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    [Theory]
    [InlineData("""{"type":"object","anyOf":[{"properties":{"site":{"type":"string","x-mcp-header":"Site"}}}]}""")]
    [InlineData("""{"type":"object","properties":{"x":{"type":"array","items":{"type":"string","x-mcp-header":"Site"}}}}""")]
    [InlineData("""{"type":"object","$defs":{"x":{"type":"string","x-mcp-header":"Site"}},"properties":{"x":{"$ref":"#/$defs/x"}}}""")]
    [InlineData("""{"type":"object","if":{"properties":{"site":{"type":"string","x-mcp-header":"Site"}}}}""")]
    [InlineData("""{"type":"object","dependentSchemas":{"x":{"properties":{"site":{"type":"string","x-mcp-header":"Site"}}}}}""")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"string","x-mcp-header":"Site"}}""")]
    [InlineData("""{"type":"object","properties":{"x":{"type":"array","prefixItems":[{"type":"string","x-mcp-header":"Site"}]}}}""")]
    public async Task BackendUnreachableAnnotationExcludesOnlyTheAffectedTool(string schema)
    {
        await using var backend = new WireBackend
        {
            Tools = "[{\"name\":\"search\",\"inputSchema\":" + schema + "}," +
                """{"name":"read","inputSchema":{"type":"object","properties":{"site":{"type":"string","x-mcp-header":"Site"}}}}]"""
        };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token();
        var list = await WireBackend.SendAsync(client, token);
        var tool = Assert.Single(list["result"]!["tools"]!.AsArray());
        Assert.Equal("find__read", (string?)tool!["name"]);
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search"))["error"]);
        Assert.Empty(backend.Calls);
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__read"))["result"]);
        Assert.Equal("read", (string?)Assert.Single(backend.Calls).Body["params"]!["name"]);
    }

    [Theory]
    [InlineData("""{"type":"object","examples":[{"x-mcp-header":"Example"}]}""")]
    [InlineData("""{"type":"object","properties":{"metadata":{"default":{"x-mcp-header":"Site"}}}}""")]
    [InlineData("""{"type":"object","properties":{"metadata":{"const":{"x-mcp-header":"Site"}}}}""")]
    [InlineData("""{"type":"object","properties":{"metadata":{"enum":[{"x-mcp-header":"Site"}]}}}""")]
    [InlineData("""{"type":"object","properties":{"x-mcp-header":{"type":"string"}},"$defs":{"x-mcp-header":{"type":"object"}}}""")]
    public async Task BackendHeaderKeywordInDataOrNamesPreservesTheSchema(string schema)
    {
        await using var backend = new WireBackend { Tools = "[{\"name\":\"search\",\"inputSchema\":" + schema + "}]" };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token();
        var list = await WireBackend.SendAsync(client, token);
        var tool = Assert.Single(list["result"]!["tools"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(schema), tool!["inputSchema"]));

        var arguments = JsonNode.Parse("""{"x-mcp-header":"Example","metadata":{"x-mcp-header":"Site"}}""")!.AsObject();
        var result = await WireBackend.SendAsync(client, token, "find__search", arguments: arguments);
        Assert.NotNull(result["result"]);
        var call = Assert.Single(backend.Calls);
        Assert.True(JsonNode.DeepEquals(arguments, call.Body["params"]!["arguments"]));
        Assert.DoesNotContain(call.Headers.Keys, key => key.StartsWith("Mcp-Param-", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("south")]
    [InlineData("=?base64?%%?=")]
    [InlineData("=?base64?/w==?=")]
    [InlineData("=?base64?c291dGg=?=")]
    [InlineData("north, north")]
    public async Task BackendHeaderMismatchReturnsBadRequestWithoutDispatch(string? field)
    {
        await using var backend = new WireBackend();
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var error = await WireBackend.SendAsync(client, Token(), "find__search", change: r =>
        {
            r.Headers.Remove("Mcp-Param-Site");
            if (field != null)
                r.Headers.TryAddWithoutValidation("Mcp-Param-Site", field);
        }, expected: HttpStatusCode.BadRequest);
        Assert.Equal(-32020, (int)error["error"]!["code"]!);
        Assert.Equal(13, (int)error["id"]!);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task BackendOlderClientCanCallWithoutParameterHeaders()
    {
        await using var backend = new WireBackend();
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var result = await WireBackend.SendAsync(client, Token(), "find__search", legacy: true);
        Assert.NotNull(result["result"]);
        Assert.Equal("north", Assert.Single(backend.Calls).Headers["Mcp-Param-Site"]);
    }

    [Fact]
    public async Task BackendNestedHeadersMatchDecodedArgumentsAndOmitAbsentOrNullValues()
    {
        await using var backend = new WireBackend
        {
            Tools = """
            [{"name":"search","inputSchema":{"type":"object","properties":{
                "settings":{"type":"object","properties":{
                    "region":{"type":"string","x-mcp-header":"Site"},
                    "page":{"type":"integer","x-mcp-header":"Page"},
                    "exact":{"type":"boolean","x-mcp-header":"Exact"}}},
                "tag":{"type":["string","null"],"x-mcp-header":"Tag"}}}}]
            """
        };
        await using var portal = await StartBackend(backend);
        using var client = BackendHttp(portal);
        var token = Token();
        var args = new JsonObject
        {
            ["settings"] = new JsonObject { ["region"] = "Hello, 世界", ["page"] = 42, ["exact"] = true },
            ["tag"] = null
        };
        void AddHeaders(HttpRequestMessage request)
        {
            request.Headers.Add("mcp-param-site", "=?base64?SGVsbG8sIOS4lueVjA==?=");
            request.Headers.Add("Mcp-Param-Page", "42.0");
            request.Headers.Add("Mcp-Param-Exact", "true");
        }

        var ok = await WireBackend.SendAsync(client, token, "find__search", arguments: args, change: AddHeaders);
        Assert.NotNull(ok["result"]);
        var call = Assert.Single(backend.Calls);
        Assert.Equal("=?base64?SGVsbG8sIOS4lueVjA==?=", call.Headers["Mcp-Param-Site"]);
        Assert.Equal("42", call.Headers["Mcp-Param-Page"]);
        Assert.Equal("true", call.Headers["Mcp-Param-Exact"]);
        Assert.False(call.Headers.ContainsKey("Mcp-Param-Tag"));

        var absent = await WireBackend.SendAsync(client, token, "find__search", arguments: new());
        Assert.NotNull(absent["result"]);
        Assert.DoesNotContain(backend.Calls.Last().Headers.Keys, k => k.StartsWith("Mcp-Param-", StringComparison.OrdinalIgnoreCase));
        foreach (var header in new[] { "Site", "Page", "Exact", "Tag" })
        {
            var mismatch = await WireBackend.SendAsync(client, token, "find__search", arguments: (JsonObject)args.DeepClone(),
                change: r =>
                {
                    AddHeaders(r);
                    r.Headers.Remove("Mcp-Param-" + header);
                    r.Headers.Add("Mcp-Param-" + header, "seeded-wrong");
                }, expected: HttpStatusCode.BadRequest);
            Assert.Equal(-32020, (int)mismatch["error"]!["code"]!);
        }
        Assert.Equal(2, backend.Calls.Count());
    }
}

using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class EntraTests
{
    [Theory]
    [InlineData("""{"type":"object","anyOf":[{"properties":{"site":{"type":"string","x-mcp-header":"Site"}}}]}""")]
    [InlineData("""{"type":"object","properties":{"x":{"type":"array","items":{"type":"string","x-mcp-header":"Site"}}}}""")]
    [InlineData("""{"type":"object","$defs":{"x":{"type":"string","x-mcp-header":"Site"}},"properties":{"x":{"$ref":"#/$defs/x"}}}""")]
    [InlineData("""{"type":"object","if":{"properties":{"site":{"type":"string","x-mcp-header":"Site"}}}}""")]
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
}

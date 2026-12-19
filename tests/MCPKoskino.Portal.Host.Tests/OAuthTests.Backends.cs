using System.Text.Json.Nodes;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task BackendOpaqueRelayIsBoundToOneTargetWithBothPortalBearerTypes()
    {
        var reference = await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        var exchanges = provider.Exchanges;
        WireBackend.Relay(graph);
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = new JsonArray("search", "issues"));
        graph.Edit("backends/issues", f => f["auth"] = JsonNode.Parse("""
            {"mode":"fixedHeaders","headers":[{"name":"Authorization","secret":"search_token"}]}
            """));
        await using var target = new WireBackend();
        await using var other = new WireBackend();
        await target.StartAsync();
        await other.StartAsync();
        await using var portal = await StartAsync(graph, provider);
        target.Attach(portal);
        other.Attach(portal, "issues");
        using var client = Http(portal);

        foreach (var bearer in new[] { direct, reference })
        {
            var list = await WireBackend.SendAsync(client, bearer, credential: "seeded-oauth-list");
            Assert.Single(list["result"]!["tools"]!.AsArray());
            Assert.All(target.Messages, m =>
            {
                Assert.Equal("Bearer seeded-oauth-list", m.Headers["Authorization"]);
                Assert.False(m.Headers.ContainsKey("X-Site"));
            });
            Assert.NotEmpty(other.Messages);
            Assert.All(other.Messages, m =>
            {
                Assert.Equal("issues.example.org", m.Host);
                Assert.Equal("Bearer seeded-credential", m.Headers["Authorization"]);
                Assert.DoesNotContain("seeded-oauth", string.Join(" ", m.Headers.Values));
            });
            target.Messages.Clear();
            other.Messages.Clear();
            Assert.NotNull((await WireBackend.SendAsync(client, bearer, "find__search"))["error"]);
            Assert.Empty(target.Messages);
            var call = await WireBackend.SendAsync(client, bearer, "find__search", "seeded-oauth-call", "seeded-space");
            Assert.NotNull(call["result"]);
            Assert.Single(target.Calls);
            Assert.Empty(other.Messages);
            Assert.All(target.Messages, m =>
            {
                Assert.Equal("Bearer seeded-oauth-call", m.Headers["Authorization"]);
                Assert.Equal("seeded-space", m.Headers["X-Site"]);
                var traffic = string.Join(" ", m.Headers.Values) + m.Body;
                Assert.DoesNotContain(reference, traffic);
                Assert.DoesNotContain(direct, traffic);
            });
            target.Messages.Clear();
        }
        Assert.Equal(exchanges, provider.Exchanges);
        Assert.Equal(false, await Sql("""
            SELECT EXISTS (SELECT FROM "OpenIddictTokens" t WHERE row_to_json(t)::text LIKE '%seeded-oauth%')
              OR EXISTS (SELECT FROM "OpenIddictAuthorizations" a WHERE row_to_json(a)::text LIKE '%seeded-oauth%')
            """));
    }

    [Fact]
    public async Task CatalogDegradationNoticeOnlyFollowsOperationalFailures()
    {
        var reference = await Redeem(first, await Code());
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = new JsonArray("search"));
        await using var target = new WireBackend { FailOn = "tools/list", Status = 403 };
        await target.StartAsync();
        await using var portal = await StartAsync(graph, provider);
        target.Attach(portal);
        using var client = Http(portal);

        // Browser handoffs require the same mapping revision at both replicas.
        await using var peer = await StartAsync(graph, provider);
        using var entry = Http(peer);
        foreach (var failure in new[] { false, true })
        {
            target.Status = failure ? 503 : 403;
            var list = await WireBackend.SendAsync(client, reference);
            Assert.NotNull(list[failure ? "error" : "result"]);
            var callback = await Begin(entry, provider, null);
            using var page = await Send(client, callback.Path, callback.Cookies);
            page.EnsureSuccessStatusCode();
            var html = await page.Content.ReadAsStringAsync(Ct);
            Assert.Equal(failure, html.Contains("Some tools may be missing", StringComparison.Ordinal));
            Assert.DoesNotContain("seeded-", html);
            Assert.DoesNotContain("search.example.org", html);
            Assert.DoesNotContain(reference, html);
        }
    }

    [Fact]
    public async Task CatalogCursorCrossesReplicasButRejectsChangedPolicyAndClientType()
    {
        var reference = await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = new JsonArray("search"));
        graph.Edit("backends/search", f => f["settings"]!["allowAll"] = true);
        await using var target = new WireBackend { Tools = WireBackend.ToolData(Enumerable.Range(0, 101).Select(i => $"item{i:D3}")) };
        await target.StartAsync();

        async Task<JsonNode> List(string bearer, string? cursor)
        {
            await using var portal = await StartAsync(graph, provider);
            target.Attach(portal);
            using var client = Http(portal);
            return await WireBackend.SendAsync(client, bearer, cursor: cursor);
        }

        var cursor = (string)(await List(reference, null))["result"]!["nextCursor"]!;
        var last = await List(reference, cursor);
        Assert.Equal("find__item100", (string?)Assert.Single(last["result"]!["tools"]!.AsArray())!["name"]);
        Assert.NotNull((await List(direct, cursor))["error"]);
        File.WriteAllText(graph.Token, "Bearer seeded-rotated");
        Assert.NotNull((await List(reference, cursor))["error"]);
        File.WriteAllText(graph.Token, "Bearer seeded-credential");
        graph.Edit("backends/search", f => f["settings"]!["deny"] = new JsonArray("absent"));
        Assert.NotNull((await List(reference, cursor))["error"]);
        graph.Edit("backends/search", f => f["settings"]!.AsObject().Remove("deny"));
        graph.Edit("policies/engineering", p => p["anyOf"]![0]!["anyRole"]!.AsArray().Add("NewRole"));
        Assert.NotNull((await List(reference, cursor))["error"]);
        Assert.Empty(target.Calls);
    }
}

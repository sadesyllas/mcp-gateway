using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private void MapSearch(string assignments) =>
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = JsonNode.Parse(assignments));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MappingChangesRetireCursorsAndContinuationsDespiteUnchangedCatalog(bool relay)
    {
        var reference = await Redeem(first, await Code());
        var token = relay ? reference : provider.AccessToken!;
        if (relay)
            WireBackend.Relay(graph);
        graph.Edit("backends/search", b => b["settings"]!["allowAll"] = true);
        const string original = """[{"backend":"search","prefix":"query"}]""";
        MapSearch(original);
        await using var target = new WireBackend { Reply = AskOnce };
        target.Tools = target.Tools[..^1] + "," + WireBackend.ToolData(Enumerable.Range(0, 110).Select(i => "tool" + i))[1..];
        await target.StartAsync();
        const string name = "query__search";
        string cursor;
        JsonNode pending;
        await using (var app = await StartAsync(graph, provider))
        {
            target.Attach(app);
            using var client = Http(app);
            cursor = (string)(await WireBackend.SendAsync(client, token, credential: "seeded-relay"))["result"]!["nextCursor"]!;
            pending = (await Call(client, token, name: name))["result"]!;
            Assert.NotNull(pending?["requestState"]);
            Assert.Single(target.Calls);
        }

        // Even a deny of a future tool changes the allow-all policy. Returning to
        // the old graph must not resurrect either handle.
        foreach (var mappings in new[] { """[{"backend":"search","prefix":"query","deny":["future"]}]""", original })
        {
            MapSearch(mappings);
            await using var next = await StartAsync(graph, provider);
            target.Attach(next);
            using var client = Http(next);
            target.Messages.Clear();
            Assert.NotNull((await WireBackend.SendAsync(client, token, credential: "seeded-relay", cursor: cursor))["error"]);
            Assert.NotNull((await Call(client, token, pending, 2, name: name))["error"]);
            Assert.Empty(target.Messages);
            Assert.NotNull((await Call(client, token, name: name))["result"]?["requestState"]);
            Assert.Single(target.Calls);
        }
    }

    [Fact]
    public async Task MappingChangesRequireNewConsentButPreserveTheGrantAndRejectStaleForms()
    {
        BackendGraph();
        const string narrow = """[{"backend":"search","allow":["search"]}]""";
        MapSearch(narrow);
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read") };
        await target.StartAsync();
        using var oauth = new IndependentProvider();
        string reference;
        string direct;
        Guid generation;
        (string Cookies, string Csrf) oldChoice;
        (string Path, string Cookies) oldCallback;
        await using (var app = await StartAsync(graph, provider))
        {
            target.Attach(app);
            oauth.Attach(app);
            using var http = Http(app);
            var login = await Connect(http, http, oauth);
            using var accepted = await Send(http, login.Path, login.Cookies);
            using var result = await Receipt(http, accepted, login.Cookies);
            reference = await CompleteLogin(http, result, login.Cookies);
            generation = (await SearchGrant(app).ReadAsync(Ct))!.Generation;
            direct = provider.AccessToken!;
            await WireBackend.SendAsync(http, direct);
            using var approve = await Choose(http, await Consent(http, http, null), "approve");
            approve.EnsureSuccessStatusCode();
            oldChoice = await Consent(http, http);
            oldCallback = await Connect(http, http, oauth);
            foreach (var token in new[] { reference, direct })
                Assert.Single((await WireBackend.SendAsync(http, token))["result"]!["tools"]!.AsArray());
        }

        EnableForms();
        await using (var app = await StartAsync(graph, provider))
        {
            target.Attach(app);
            oauth.Attach(app);
            using var http = Http(app);
            target.Messages.Clear();
            using var stale = await Choose(http, oldChoice, "keep");
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            using var late = await Send(http, oldCallback.Path, oldCallback.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
            Assert.False((await SearchGrant(app).InspectAsync(Ct))!.LoginPending);
            foreach (var token in new[] { reference, direct })
            {
                Assert.Empty((await WireBackend.SendAsync(http, token))["result"]!["tools"]!.AsArray());
                Assert.NotNull((await WireBackend.SendAsync(http, token, "find__read", arguments: new()))["error"]);
            }
            Assert.Empty(target.Messages);
            using var renewed = await Choose(http, await Consent(http, http), "approve");
            renewed.EnsureSuccessStatusCode();
            Assert.Equal(generation, (await SearchGrant(app).ReadAsync(Ct))!.Generation);
            Assert.NotNull((await WireBackend.SendAsync(http, reference, "find__read", arguments: new()))["result"]);
            Assert.Single(target.Calls);
            Assert.False((await SearchGrant(app, null).ReadAsync(Ct))!.Approved);
            Assert.Equal(1, oauth.Exchanges);
        }

        foreach (var mappings in new[] { narrow, "[]", narrow })
        {
            MapSearch(mappings);
            await using var app = await StartAsync(graph, provider);
            target.Attach(app);
            using var http = Http(app);
            target.Messages.Clear();
            Assert.Empty((await WireBackend.SendAsync(http, reference))["result"]!["tools"]!.AsArray());
            using var stale = await Choose(http, oldChoice, "keep");
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            Assert.Empty(target.Messages);
            if (mappings == "[]")
                continue;
            var grant = SearchGrant(app);
            Assert.False((await grant.ReadAsync(Ct))!.Approved);
            Assert.True(await grant.ApproveAsync(generation, Ct));
        }
    }
}

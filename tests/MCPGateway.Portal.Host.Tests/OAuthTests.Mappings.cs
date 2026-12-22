using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private void MapSearch(string assignments) =>
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = JsonNode.Parse(assignments));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MappingChangesRetireCursorsAndContinuationsDespiteUnchangedCatalog(bool relay)
    {
        var reference = await Redeem(first, await Code());
        var token = relay ? reference : provider.AccessToken!;
        if (relay)
            WireBackend.Relay(graph);
        graph.Edit("backends/search", b => b["tools"]!["allow"] = new JsonArray("*"));
        const string original = """[{"name":"search"}]""";
        MapSearch(original);
        await using var target = new WireBackend { Reply = AskOnce };
        target.Tools = target.Tools[..^1] + "," + WireBackend.ToolData(Enumerable.Range(0, 110).Select(i => "tool" + i))[1..];
        await target.StartAsync();
        const string name = "find__search";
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
        foreach (var mappings in new[] { """[{"name":"search","tools":{"deny":["future"]}}]""", original })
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
        const string narrow = """[{"name":"search","tools":{"allow":["search"]}}]""";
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

        var removed = false;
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
            {
                removed = true;
                continue;
            }
            var grant = SearchGrant(app);
            if (removed)
            {
                Assert.Null(await grant.ReadAsync(Ct));
                Assert.False(await grant.ApproveAsync(generation, Ct));
                continue;
            }
            Assert.False((await grant.ReadAsync(Ct))!.Approved);
            Assert.True(await grant.ApproveAsync(generation, Ct));
        }
    }

    [Fact]
    public async Task MappingPortalRollbackKeepsCallbacksFormsAndDirectRequestsRetired()
    {
        BackendGraph();
        using var oauth = new IndependentProvider();
        (string Cookies, string Csrf) form;
        (string Path, string Cookies) login;
        await using (var original = await StartAsync(graph, provider))
        {
            oauth.Attach(original);
            using var client = Http(original);
            form = await Consent(client, client);
            login = await Connect(client, client, oauth);
            await WireBackend.SendAsync(client, provider.AccessToken!);
            var active = await ManageAsync(client, client);
            Assert.Contains(Proxy, active.Html);
            Assert.Contains("connection attempt is pending", active.Html);
        }

        foreach (var assignments in new[] { """[{"name":"search"},{"name":"issues"}]""", """[{"name":"search"}]""" })
        {
            MapSearch(assignments);
            await using var a = await StartAsync(graph, provider);
            await using var b = await StartAsync(graph, provider);
            oauth.Attach(a);
            oauth.Attach(b);
            using var left = Http(a);
            using var right = Http(b);
            using var rejected = await Send(left, login.Path, login.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using var stale = await Choose(right, form, "connect");
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            Assert.Equal(0, oauth.Exchanges);
            Assert.Null(await SearchGrant(a).ReadAsync(Ct));
            var visit = await ManageAsync(left, right);
            Assert.Contains("No pending direct clients", visit.Html);
            Assert.DoesNotContain(Proxy, visit.Html);
        }
    }

    [Fact]
    public async Task MappingPortalLoginStatusFollowsTheLiveWizardAcrossReplicas()
    {
        BackendGraph();
        using var oauth = new IndependentProvider();
        await using (var original = await StartAsync(graph, provider))
        {
            oauth.Attach(original);
            using var client = Http(original);
            await Connect(client, client, oauth);
            Assert.True((await SearchGrant(original).InspectAsync(Ct))!.LoginPending);
        }

        MapSearch("""[{"name":"search"},{"name":"issues"}]""");
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        oauth.Attach(a);
        oauth.Attach(b);
        using var left = Http(a);
        using var right = Http(b);
        async Task Check(bool expected)
        {
            Assert.Equal(expected, (await SearchGrant(a).InspectAsync(Ct))!.LoginPending);
            var visit = await ManageAsync(left, right);
            Assert.Equal(expected, visit.Html.Contains("connection attempt is pending", StringComparison.Ordinal));
        }

        await Check(false);
        var fresh = await Connect(right, left, oauth);
        await Check(true);
        using var success = await Send(right, fresh.Path, fresh.Cookies);
        using var result = await Receipt(left, success, fresh.Cookies);
        result.EnsureSuccessStatusCode();
        Assert.True((await SearchGrant(b).ReadAsync(Ct))!.Approved);
        using var replay = await Send(left, fresh.Path, fresh.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(1, oauth.Exchanges);
        await Check(false);
    }

    [Theory]
    [InlineData("""[{"name":"search"}]""", """[{"name":"search"},{"name":"issues"}]""")]
    [InlineData("""[{"name":"search"},{"name":"issues"}]""", """[{"name":"issues"},{"name":"search"}]""")]
    [InlineData("""[{"name":"search"},{"name":"issues"}]""", """[{"name":"search"}]""")]
    public async Task MappingPortalRollbackDoesNotRestoreCursors(string before, string changed)
    {
        var token = await Redeem(first, await Code());
        graph.Edit("backends/search", b => b["tools"]!["allow"] = new JsonArray("*"));
        await using var target = new WireBackend { Tools = WireBackend.ToolData(Enumerable.Range(0, 101).Select(i => "tool" + i)) };
        await target.StartAsync();
        MapSearch(before);
        string cursor;
        await using (var original = await StartAsync(graph, provider))
        {
            target.Attach(original);
            using var client = Http(original);
            cursor = (string)(await WireBackend.SendAsync(client, token))["result"]!["nextCursor"]!;
        }

        target.Messages.Clear();
        foreach (var assignments in new[] { changed, before })
        {
            MapSearch(assignments);
            await using var next = await StartAsync(graph, provider);
            target.Attach(next);
            using var client = Http(next);
            Assert.NotNull((await WireBackend.SendAsync(client, token, cursor: cursor))["error"]);
            Assert.Empty(target.Messages);
        }
    }
}

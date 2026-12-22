using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedeploymentRetainsFixedGrantsOnlyForEligibleOwnerTenants(bool westAlsoServesA)
    {
        const string x = "cloudflare-mcp";
        const string tenantA = "33333333-3333-4333-8333-333333333333";
        SharedGraph();
        MapSearch("""[{"name":"alpha"}]""");
        // Engineering permits tenant A for workloads only. Both tenants use
        // the same object ID and application ID in this delegated-user test.
        File.Copy(Path.Combine(graph.Root, "policies/engineering.json"), Path.Combine(graph.Root, "policies/both.json"));
        graph.Edit("policies/both", p =>
        {
            p["tenants"]!.AsArray().Add(tenantA);
        });
        graph.Edit("portals/" + x, p => p["policies"]![0] = "both");
        if (westAlsoServesA)
            graph.Edit("portals/west", p => p["policies"]![0] = "both");
        var b = SearchCaller(null);
        var a = b with { Identity = b.Identity with { TenantId = Guid.Parse(tenantA) } };
        var token = provider.DirectToken(Proxy);
        await using var target = new WireBackend();
        await target.StartAsync();
        GrantSnapshot liveA, liveB;
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var grantA = store.Open(x, "alpha", a);
            var grantB = store.Open("west", "alpha", b);
            await Replace(grantA);
            await Replace(grantB);
            liveA = (await grantA.ReadAsync(Ct))!;
            liveB = (await grantB.ReadAsync(Ct))!;
            Assert.True(liveA.Approved && liveB.Approved);
        }

        foreach (var rollback in new[] { false, true })
        {
            MapSearch(rollback ? """[{"name":"alpha"}]""" : "[]");
            var config = graph.Load();
            var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
            Assert.Equal(rollback || westAlsoServesA ? 0L : 1L, preview.Counts["retiredGrants"]);
            Assert.Equal(rollback ? 0L : 1L, preview.Counts["removedPermissions"]);
            const string rows = "SELECT count(*) FROM backend_auth.named_grants";
            Assert.Equal(rollback && !westAlsoServesA ? 1L : 2L, await Sql(rows));
            var applied = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, preview.Receipt, Ct);
            Assert.Equal(preview.Counts, applied.Counts);
            graph.Published = config.Fingerprint;
            Assert.Equal(westAlsoServesA ? 2L : 1L, await Sql(rows));
            await using var left = await StartAsync(graph, provider);
            await using var right = await StartAsync(graph, provider);
            var store = left.Services.GetRequiredService<IGrantStore>();
            var kept = (await store.Open("west", "alpha", b).ReadAsync(Ct))!;
            Assert.True(kept.Approved);
            Assert.Equal((liveB.Generation, liveB.Approval, liveB.Deadline, liveB.StoredUntil),
                (kept.Generation, kept.Approval, kept.Deadline, kept.StoredUntil));
            target.Attach(right, "alpha");
            target.Messages.Clear();
            using var west = Http(right);
            west.DefaultRequestHeaders.Host = "west.example.org";
            Assert.NotNull((await Call(west, token, name: "a__search"))["result"]);
            Assert.Equal("Bearer seeded-same-token", Assert.Single(target.Calls).Headers["Authorization"]);
            if (!rollback)
                continue;
            var restored = store.Open(x, "alpha", a);
            var grant = await restored.ReadAsync(Ct);
            if (westAlsoServesA)
            {
                Assert.False(grant!.Approved);
                Assert.Equal((liveA.Generation, liveA.Deadline, liveA.StoredUntil),
                    (grant.Generation, grant.Deadline, grant.StoredUntil));
            }
            else
                Assert.Null(grant);
            Assert.Equal(westAlsoServesA, await restored.ApproveAsync(liveA.Generation, Ct));
        }
    }

    [Fact]
    public async Task RedeploymentRetainsSessionsAndSharedCredentialsButNeverInfersConsent()
    {
        // X is the local portal, R is west. Alpha is shared Y and beta is selectable Z.
        var reference = await Redeem(first, await Code());
        var direct = provider.DirectToken(OtherApplication);
        var workload = await WorkloadAsync();
        var header = File.ReadAllText(Path.Combine(graph.Root, "backends/search.json"));
        SharedGraph();
        File.WriteAllText(Path.Combine(graph.Root, "backends/search.json"), header);
        graph.Edit("backends/beta", b => b["maxUserConnections"] = 1);
        LabelApplication("Engineering desktop");

        using var oauth = new IndependentProvider { Registered = "registered-alpha", Access = "seeded-shared" };
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read") };
        await target.StartAsync();
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        const string z = """{"name":"beta","connection":{"mode":"selectable","id":"space","allNames":true,"allowCreate":true}}""";
        string? westToken = null;
        GrantSnapshot? initial = null;
        (string Html, string Cookie, string Csrf)? stale = null;
        var keys = await Sql("""SELECT count(*) FROM "DataProtectionKeys" """);
        foreach (var (phase, assignments) in new[]
        {
            ("header", """[{"name":"search"}]"""),
            ("addY", """[{"name":"search"},{"name":"alpha"}]"""),
            ("addZ", $$"""[{"name":"search"},{"name":"alpha"},{{z}}]"""),
            ("reorder", $$"""[{"name":"alpha"},{"name":"search"},{{z}}]"""),
            ("removeY", $$"""[{"name":"search"},{{z}}]"""),
            ("removeZ", """[{"name":"search"}]"""),
            ("restore", $$"""[{"name":"search"},{"name":"alpha"},{{z}}]""")
        })
        {
            MapSearch(assignments);
            var expected = graph.Load();
            await using var left = await StartAsync(graph, provider);
            await using var right = await StartAsync(graph, provider);
            foreach (var app in new[] { left, right })
            {
                Assert.Equal(expected.Fingerprint, app.Services.GetRequiredService<PortalConfiguration>().Fingerprint);
                oauth.Attach(app);
                foreach (var id in new[] { "alpha", "beta", "search" })
                    target.Attach(app, id);
            }
            using var a = Http(left);
            using var b = Http(right);
            using var west = Http(right);
            west.DefaultRequestHeaders.Host = "west.example.org";
            await using var ingress = await AlternatingIngress(a, b);
            await using var browser = await Browser(playwright, ingress, endpoints);
            var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
            page.SetDefaultTimeout(7500);
            async Task<string> Finish(HttpClient http, string origin)
            {
                await ChooseConnectionAction(page, "finish");
                await page.WaitForURLAsync(WebRedirect + "?*");
                return await Redeem(http, QueryHelpers.ParseQuery(new Uri(page.Url).Query)["code"].ToString(),
                    Client, WebRedirect, origin + "mcp");
            }
            async Task CallAs(HttpClient http, string token, string name, string? credential)
            {
                target.Messages.Clear();
                var result = await Call(http, token, name: name);
                if (credential == null)
                {
                    Assert.True(result["error"] != null || result["result"]?["isError"]?.GetValue<bool>() == true, name);
                    Assert.Empty(target.Messages);
                    return;
                }
                Assert.NotNull(result["result"]);
                Assert.Equal("Bearer " + credential, Assert.Single(target.Calls).Headers["Authorization"]);
            }

            if (phase == "header")
            {
                var parameters = Request();
                parameters["resource"] = West + "mcp";
                parameters["redirect_uri"] = WebRedirect;
                await page.GotoAsync(QueryHelpers.AddQueryString(West + "authorize", parameters));
                await ChooseConnectionAction(page, "connect");
                westToken = await Finish(west, West);
            }
            var store = right.Services.GetRequiredService<IGrantStore>();
            var shared = (await store.Open("west", "alpha", SearchCaller()).ReadAsync(Ct))!;
            initial ??= shared;
            Assert.True(shared.Approved);
            Assert.Equal((initial.Generation, initial.Approval, initial.Deadline, initial.StoredUntil),
                (shared.Generation, shared.Approval, shared.Deadline, shared.StoredUntil));
            Assert.Equal(keys, await Sql("""SELECT count(*) FROM "DataProtectionKeys" """));
            Assert.Equal(true, await Sql("""SELECT EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Status"='valid')"""));
            await CallAs(west, westToken!, "a__search", "seeded-shared");

            if (stale is { } submission)
            {
                using var rejected = await Send(b, "/connections", submission.Cookie, new()
                {
                    ["csrf"] = submission.Csrf,
                    ["client"] = Field(submission.Html, "client")
                });
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                stale = null;
            }
            var hasY = phase is "addY" or "addZ" or "reorder" or "restore";
            var hasZ = assignments.Contains(z, StringComparison.Ordinal);
            var retainsY = phase is "addZ" or "reorder";
            var retainsZ = phase is "reorder" or "removeY";
            var interactive = hasY || hasZ;
            Assert.DoesNotContain("Review access", (await ManageAsync(a, b)).Html);
            foreach (var token in new[] { workload, reference, direct })
            {
                var y = token != workload && retainsY;
                var named = token != workload && retainsZ;
                await CallAs(a, token, "find__search", "seeded-credential");
                await CallAs(b, token, "a__search", y ? "seeded-shared" : null);
                await CallAs(a, token, "personal_b__read", named ? "seeded-personal" : null);
                foreach (var method in new[] { "initialize", "server/discover", "tools/list" })
                {
                    using var response = await Protocol(b, token, method, method == "initialize");
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    var html = (await ManageAsync(a, b)).Html;
                    Assert.Equal(token == direct && interactive, html.Contains("Review access", StringComparison.Ordinal));
                }
                var tools = (await WireBackend.SendAsync(a, token))["result"]!["tools"]!.AsArray();
                var names = tools.Select(t => (string)t!["name"]!).ToArray();
                Assert.Contains("find__search", names);
                Assert.Equal(y, names.Contains("a__search"));
                Assert.Equal(named, names.Contains("personal_b__read"));
            }

            await OpenReview(page);
            if (hasY)
                await ChooseConnectionAction(page, retainsY ? "keep" : "approve");
            if (hasZ)
            {
                if (retainsZ)
                    await ChooseConnectionAction(page, "choose:personal");
                else
                {
                    Assert.Contains("No eligible connections saved", await page.InnerTextAsync("main"));
                    await page.GetByLabel("New connection name").FillAsync("personal");
                    await ChooseConnectionAction(page, "create");
                    oauth.Registered = "registered-beta";
                    oauth.Access = phase == "restore" ? "seeded-fresh" : "seeded-personal";
                }
                await ChooseConnectionAction(page, retainsZ ? "keep" : "connect");
            }
            var temporary = await Finish(b, Origin);
            await page.GotoAsync(Origin + "connections");
            if (interactive)
            {
                await page.GetByRole(AriaRole.Radio, new() { Name = OtherApplication }).CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Review access" }).ClickAsync();
                if (hasY)
                {
                    await CallAs(b, direct, "a__search", retainsY ? "seeded-shared" : null);
                    await ChooseConnectionAction(page, retainsY ? "keep" : "approve");
                }
                if (hasZ)
                {
                    await ChooseConnectionAction(page, "choose:personal");
                    await CallAs(a, direct, "personal_b__read", retainsZ ? "seeded-personal" : null);
                    await ChooseConnectionAction(page, retainsZ ? "keep" : "approve");
                }
                Assert.Contains("Review complete", await page.InnerTextAsync("main"));
                await page.GotoAsync(Origin + "connections");
            }
            Assert.False(await page.GetByRole(AriaRole.Radio).IsVisibleAsync());
            await page.Locator("button[name=logout]").ClickAsync();
            await List(a, temporary, HttpStatusCode.Unauthorized);
            foreach (var token in new[] { direct, reference })
            {
                await CallAs(b, token, "a__search", hasY ? "seeded-shared" : null);
                await CallAs(a, token, "personal_b__read", hasZ ? oauth.Access : null);
                var names = (await WireBackend.SendAsync(b, token))["result"]!["tools"]!.AsArray();
                Assert.Equal(hasY, names.Any(t => (string)t!["name"]! == "a__search"));
                Assert.Equal(hasZ, names.Any(t => (string)t!["name"]! == "personal_b__read"));
            }
            Assert.Equal(hasZ ? 2L : 1L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
            if (interactive)
            {
                stale = await ApplicationDashboard(a, b);
                Assert.NotEmpty(Field(stale.Value.Html, "client"));
            }
        }
        Assert.Equal(3, oauth.Exchanges);
    }

    [Fact]
    public async Task RedeploymentLabelOnlyRestartKeepsRequestsAndPermissionOnTheOriginalApplication()
    {
        BackendGraph();
        LabelApplication("Before");
        graph.Edit("clients/cli", p => p["clientId"] = Proxy);
        await using var target = new WireBackend();
        await target.StartAsync();
        var token = provider.DirectToken(Proxy);
        var other = provider.DirectToken(OtherApplication);
        await using var left = await StartAsync(graph, provider);
        target.Attach(left);
        using var a = Http(left);
        await Replace(SearchGrant(left, Proxy));
        await List(a, token, HttpStatusCode.OK);
        var original = await ApplicationDashboard(a, a);
        var handle = Field(original.Html, "client");
        Assert.NotEmpty(handle);
        Assert.Contains("Before", original.Html);
        var generation = await Sql("SELECT generation FROM backend_auth.deployment");
        var deadline = await Sql("""SELECT "ExpiresAt" FROM "Interactions" WHERE "Id" LIKE '%.%' """);

        // Suppress the fixture's automatic publication. A real startup must
        // accept these changes with the original replica still serving.
        LabelApplication("Renamed");
        MapSearch("""[{"name":"search","connection":"default"}]""");
        graph.Published = graph.Load().Fingerprint;
        await using var right = await StartAsync(graph, provider);
        target.Attach(right);
        using var b = Http(right);
        Assert.Equal(generation, await Sql("SELECT generation FROM backend_auth.deployment"));
        var updated = await ApplicationDashboard(a, b);
        Assert.Contains("Renamed", updated.Html);
        Assert.Equal(handle, Field(updated.Html, "client"));
        Assert.Equal(deadline, await Sql("""SELECT "ExpiresAt" FROM "Interactions" WHERE "Id" LIKE '%.%' """));
        using var selected = await Send(b, "/connections", original.Cookie, new() { ["csrf"] = original.Csrf, ["client"] = handle });
        var review = await selected.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Renamed", review);
        Assert.Contains(Proxy, review);
        Assert.False((await SearchGrant(left, null).ReadAsync(Ct))!.Approved);
        using var approved = await Choose(a, (original.Cookie + "; " + Cookies(selected), Field(review)), "approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.True((await SearchGrant(right, null).ReadAsync(Ct))!.Approved);
        Assert.True((await SearchGrant(right, Proxy).ReadAsync(Ct))!.Approved);
        graph.Edit("portals/cloudflare-mcp", p => p.AsObject().Remove("directApplications"));
        graph.Published = graph.Load().Fingerprint;
        await using var fallback = await StartAsync(graph, provider);
        target.Attach(fallback);
        using var c = Http(fallback);
        Assert.Equal(generation, await Sql("SELECT generation FROM backend_auth.deployment"));
        Assert.NotNull((await Call(c, token, name: "find__search"))["result"]);
        Assert.Equal("Bearer seeded-same-token", Assert.Single(target.Calls).Headers["Authorization"]);
        Assert.Empty((await WireBackend.SendAsync(c, other))["result"]!["tools"]!.AsArray());
        var unlabelled = await ApplicationDashboard(b, c);
        Assert.DoesNotContain("Renamed", unlabelled.Html);
        Assert.Contains(OtherApplication, unlabelled.Html);
        Assert.Equal(0, provider.MetadataReads);
    }

    [Theory]
    [InlineData("prefix", true, true)]
    [InlineData("proxy", true, false)]
    [InlineData("registration", false, true)]
    [InlineData("destination", false, true)]
    public async Task RedeploymentScopesRetirementAndRollbackAcrossDependentPortals(string change, bool shared, bool session)
    {
        var token = await Redeem(first, await Code());
        SharedGraph();
        MapSearch("""[{"name":"alpha"}]""");
        var path = change == "proxy" ? "entra/local" : "backends/alpha";
        var file = Path.Combine(graph.Root, path + ".json");
        var original = File.ReadAllText(file);
        const string x = "cloudflare-mcp";
        GrantSnapshot live;
        await using var target = new WireBackend();
        await target.StartAsync();
        await using (var app = await StartAsync(graph, provider))
        {
            target.Attach(app, "alpha");
            var store = app.Services.GetRequiredService<IGrantStore>();
            var y = store.Open("west", "alpha", SearchCaller());
            await Replace(y);
            live = (await y.ReadAsync(Ct))!;
            Assert.True(await store.Open(x, "alpha", SearchCaller()).ApproveAsync(live.Generation, Ct));
            using var http = Http(app);
            Assert.NotNull((await Call(http, token, name: "a__search"))["result"]);
            Assert.Single(target.Calls);
            await List(http, provider.DirectToken(Proxy), HttpStatusCode.OK);
        }

        graph.Edit(path, p =>
        {
            switch (change)
            {
                case "prefix": p["code"] = "changed"; break;
                case "proxy": p["proxy"]!["clientId"] = OtherApplication; break;
                case "registration": p["auth"]!["clientId"] = "replacement"; break;
                case "destination": p["endpoint"] = "https://replacement.example.org/mcp"; break;
            }
        });
        foreach (var rollback in new[] { false, true })
        {
            if (rollback)
                File.WriteAllText(file, original);
            await using var left = await StartAsync(graph, provider);
            await using var right = await StartAsync(graph, provider);
            target.Attach(left, "alpha");
            target.Attach(right, "alpha");
            target.Messages.Clear();
            using var http = Http(right);
            await List(http, token, session ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            var store = left.Services.GetRequiredService<IGrantStore>();
            var west = await store.Open("west", "alpha", SearchCaller()).ReadAsync(Ct);
            Assert.Equal(shared && change != "prefix", west?.Approved == true);
            if (shared)
                Assert.Equal(live.Generation, west!.Generation);
            else
                Assert.Null(west);
            Assert.Equal(0L, await Sql("""SELECT count(*) FROM "Interactions" WHERE "Id" LIKE '%.%' """));
            if (session)
                await Call(http, token, name: !rollback && change == "prefix" ? "changed__search" : "a__search");
            Assert.Empty(target.Messages);
        }
    }
}

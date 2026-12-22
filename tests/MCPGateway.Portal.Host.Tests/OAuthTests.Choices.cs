using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task ChoiceCaseVariantsReserveOneWholePrefixAcrossReplicasAndDispatchExactly()
    {
        await Redeem(first, await Code());
        var token = provider.AccessToken!;
        SharedGraph();
        const string portal = "cloudflare-mcp";
        MapSearch("""
            [{"name":"alpha","connection":{"mode":"selectable","id":"one","allNames":true,"allowCreate":true}},
             {"name":"alpha","connection":{"mode":"selectable","id":"two","allNames":true,"allowCreate":true}}]
            """);
        graph.Edit("backends/alpha", b =>
        {
            b["code"] = "issue_tracker";
            b["maxUserConnections"] = 3;
        });
        await using var target = new WireBackend();
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        target.Attach(left, "alpha");
        var user = SearchCaller(null);
        var stores = new[] { left.Services.GetRequiredService<IGrantStore>(), right.Services.GetRequiredService<IGrantStore>() };
        string[] ids = [":one", ":two"];
        string[] names = ["work_team", "WORK_team"];
        async Task<IBackendGrant> Open(int index, string name)
        {
            var store = stores[index];
            var prior = await store.ChoicesAsync(portal, "alpha", user, ids[index], Ct);
            return store.Open(portal, "alpha", user, name, prior.Current with { Creating = true });
        }
        var grants = await Task.WhenAll(Open(0, names[0]), Open(1, names[1]));
        var starts = await Task.WhenAll(grants.Select(grant => grant.BeginAsync("b", "v", Ct)));
        var winner = Array.FindIndex(starts, value => value != null);
        Assert.Single(starts.OfType<string>());
        var login = (await grants[winner].TakeAsync("b", starts[winner]!, Ct))!;
        Assert.True(await login.CommitAsync(new BackendTokens("seeded-variant", DateTimeOffset.UtcNow.AddMinutes(10)),
            ["issues.read"], "test-account", Ct));
        var loser = 1 - winner;
        Assert.Null(await grants[loser].BeginAsync("b", "v", Ct));
        await Replace(await Open(loser, "other_team"));
        using var http = Http(left);
        string Tool(string name) => name + "_issue_tracker__search";
        var list = (await WireBackend.SendAsync(http, token))["result"]!["tools"]!.AsArray();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, tool => (string?)tool!["name"] == Tool(names[winner]));
        Assert.Contains(list, tool => (string?)tool!["name"] == Tool("other_team"));
        Assert.NotNull((await WireBackend.SendAsync(http, token, Tool(names[loser])))["error"]);
        Assert.Empty(target.Calls);
        Assert.NotNull((await WireBackend.SendAsync(http, token, Tool(names[winner])))["result"]);
        Assert.Equal("Bearer seeded-variant", Assert.Single(target.Calls).Headers["Authorization"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChoicePublicationRejectsCaseFoldedCrossBackendPrefixes(bool unrestricted)
    {
        SharedGraph();
        const string portal = "cloudflare-mcp";
        graph.Edit("backends/alpha", b =>
        {
            b["code"] = "issue";
            b["maxUserConnections"] = 2;
        });
        graph.Edit("backends/beta", b => b["code"] = "WORK_issue");
        graph.Edit("backends/issues", b => b["code"] = "unused");
        const string alpha = """{"name":"alpha","connection":{"mode":"selectable","id":"one","names":["work","work_team"],"allowCreate":true}}""";
        MapSearch("[" + alpha + "]");
        var user = SearchCaller();
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var prior = await store.ChoicesAsync(portal, "alpha", user, ":one", Ct);
            await Replace(store.Open(portal, "alpha", user, "work", prior.Current with { Creating = true }));
        }
        MapSearch("[" + alpha + """,{"name":"beta","connection":{"mode":"selectable","id":"two","names":["default"]}}]""");
        if (unrestricted)
            graph.Edit("portals/" + portal, p =>
            {
                var policy = p["backends"]![1]!["connection"]!.AsObject();
                policy.Remove("names");
                policy["allNames"] = true;
            });
        var loaded = graph.Load().Portals[Host];
        Assert.False(loaded.Eligible(loaded.Backends[0], "work"));
        Assert.False(loaded.Eligible(loaded.Backends[1], "default"));
        Assert.True(loaded.Eligible(loaded.Backends[0], "work_team"));
        Assert.Null(loaded.Candidate(loaded.Backends[0], "work_issue"));
        Assert.Null(loaded.Candidate(loaded.Backends[1], "WORK_issue"));
        Assert.Equal(1, (await PublishAsync(graph))["retiredGrants"]);
    }

    [Fact]
    public async Task ChoiceApprovalOnAnotherPortalCompletesWhileSelectedNameIsBlocked()
    {
        SharedGraph();
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 2);
        foreach (var portal in new[] { "cloudflare-mcp", "west" })
            graph.Edit("portals/" + portal, p => p["backends"] = JsonNode.Parse("""[{"name":"alpha","connection":{"mode":"selectable","id":"primary","allNames":true,"allowCreate":true}}]"""));
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        async Task<(IBackendGrant Grant, Guid Generation)> Prepare(IGrantStore store, string portal, string name)
        {
            var user = SearchCaller();
            var initial = await store.ChoicesAsync(portal, "alpha", user, ":primary", Ct);
            await Replace(store.Open(portal, "alpha", user, name, initial.Current with { Creating = true }));
            var caller = SearchCaller(SecondClient);
            var choice = (await store.ChoicesAsync(portal, "alpha", caller, ":primary", Ct)).Current;
            var grant = store.Open(portal, "alpha", caller, name, choice);
            return (grant, (await grant.ReadAsync(Ct))!.Generation);
        }

        var a = await Prepare(left.Services.GetRequiredService<IGrantStore>(), "cloudflare-mcp", "one");
        var key = (string)(await Sql("""SELECT "Owner" FROM backend_auth.named_grants"""))!;
        var b = await Prepare(right.Services.GetRequiredService<IGrantStore>(), "west", "two");
        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql($"""SELECT 1 FROM backend_auth.named_grants WHERE "Owner" = '{key}' FOR UPDATE""");
        var blocked = a.Grant.ApproveAsync(a.Generation, Ct);
        await WaitForGrantLocksAsync(1);
        Assert.True(await b.Grant.ApproveAsync(b.Generation, Ct).WaitAsync(TimeSpan.FromSeconds(3), Ct));
        Assert.True((await b.Grant.ReadAsync(Ct))!.Approved);
        Assert.False(blocked.IsCompleted);
        await barrier.RollbackAsync(Ct);
        Assert.True(await blocked);
    }

    [Fact]
    public async Task ChoiceCursorCannotResumeAfterSwitchingBackToTheSameAccountAndCatalog()
    {
        var bearer = await Redeem(first, await Code());
        SharedGraph();
        graph.Edit("backends/alpha", b =>
        {
            b["tools"]!.AsObject().Remove("allow");
            b["tools"]!["allow"] = new JsonArray("*");
            b["maxUserConnections"] = 1;
        });
        const string portal = "cloudflare-mcp";
        MapSearch("""[{"name":"alpha","connection":{"mode":"selectable","id":"primary","allNames":true,"allowCreate":true}}]""");
        await using var target = new WireBackend { Tools = WireBackend.ToolData(Enumerable.Range(0, 101).Select(i => $"item{i:D3}")) };
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        target.Attach(left, "alpha");
        target.Attach(right, "alpha");
        using var a = Http(left);
        using var b = Http(right);
        var user = SearchCaller();
        var store = left.Services.GetRequiredService<IGrantStore>();
        Task<ConnectionChoices> Current() => store.ChoicesAsync(portal, "alpha", user, ":primary", Ct);
        await Replace(store.Open("west", "alpha", user));
        await Replace(store.Open(portal, "alpha", user, "new", (await Current()).Current with { Creating = true }));
        var cursor = (string)(await WireBackend.SendAsync(a, bearer))["result"]!["nextCursor"]!;
        Assert.NotNull(cursor);
        Assert.NotNull((await WireBackend.SendAsync(b, bearer, cursor: cursor))["result"]);
        foreach (var name in new[] { "default", "new" })
        {
            var choice = (await Current()).Current;
            var previous = (await store.Open(portal, "alpha", user, choice.Name!, choice).InspectAsync(Ct))!;
            var targetGrant = store.Open(portal, "alpha", user, name, choice with
            {
                Version = previous.Grant!.Version,
                Impact = previous.Portals.Single(p => p.Authority == new Uri(Origin).Authority)
            });
            Assert.True(await targetGrant.ApproveAsync((await targetGrant.InspectAsync(Ct))!.Grant!.Generation, Ct));
            Assert.NotNull((await WireBackend.SendAsync(b, bearer, cursor: cursor))["error"]);
            Assert.NotNull((await WireBackend.SendAsync(a, bearer))["result"]?["nextCursor"]);
        }
    }

    [Fact]
    public async Task ChoiceBrowserSelectsOneAccountPerMappingWithFreshDirectAndProxyConsent()
    {
        SharedGraph();
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 1);
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = JsonNode.Parse("""[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","allNames":true,"allowCreate":true}},{"name":"beta"}]"""));
        using var oauth = new IndependentProvider { Registered = "registered-alpha" };
        var prompt = false;
        await using var target = new WireBackend
        {
            Tools = WireBackend.ToolData("search", "read"),
            Reply = (m, _) => prompt && m.Method == "tools/call" ? Prompt(1, "state") : null
        };
        await target.StartAsync();
        var clock = new RefreshClock();
        await using var left = await StartAsync(graph, provider, time: clock);
        await using var right = await StartAsync(graph, provider, time: clock);
        foreach (var app in new[] { left, right })
        {
            oauth.Attach(app);
            target.Attach(app, "alpha");
            target.Attach(app, "beta");
        }
        using var a = Http(left);
        using var b = Http(right);
        using var west = Http(right);
        west.DefaultRequestHeaders.Host = "west.example.org";
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true, HasTouch = true });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        async Task Begin(string origin = Origin)
        {
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            parameters["redirect_uri"] = WebRedirect;
            await page.GotoAsync(QueryHelpers.AddQueryString(origin + "authorize", parameters));
        }
        async Task<string> Finish(string origin = Origin)
        {
            await ChooseConnectionAction(page, "finish");
            await page.WaitForURLAsync(WebRedirect + "?*");
            var code = QueryHelpers.ParseQuery(new Uri(page.Url).Query)["code"].ToString();
            return await Redeem(origin == West ? west : b, code, Client, WebRedirect, origin + "mcp");
        }
        async Task Bearer(HttpClient client, string reference, string tool, string expected)
        {
            Assert.NotNull((await Call(client, reference, name: tool))["result"]);
            Assert.Equal("Bearer " + expected, target.Calls.Last().Headers["Authorization"]);
        }

        await Begin(West);
        oauth.Access = "seeded-original";
        await ChooseConnectionAction(page, "connect");
        var original = await Finish(West);
        await Begin();
        await Screen(page, "36-choice", "Review default");
        await ChooseConnectionAction(page, "choose:default");
        await Screen(page, "43-reuse", "Use the saved account");
        await ChooseConnectionAction(page, "cancel");
        Assert.Equal(1, oauth.Exchanges);
        await Begin();
        var field = page.GetByLabel("New connection name");
        await field.FillAsync("default");
        await ChooseConnectionAction(page, "create");
        await Screen(page, "37-unavailable", "Choose another name");
        await Begin();
        await field.FillAsync("mynewone");
        await field.PressAsync("Tab");
        await page.Keyboard.PressAsync("Enter");
        await page.Locator(".decision").WaitForAsync();
        await Screen(page, "38-create", "alpha/mynewone");
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        await page.Locator("button[value=connect]").FocusAsync();
        Assert.Equal(0, await page.EvaluateAsync<int>("document.getAnimations().length"));
        oauth.Deny = true;
        await ChooseConnectionAction(page, "connect");
        await Screen(page, "44-denied", "Connection declined");
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        oauth.Deny = false;
        await Begin();
        await field.FillAsync("mynewone");
        await ChooseConnectionAction(page, "create");
        Assert.Equal(1, oauth.Exchanges);
        oauth.Access = "seeded-independent";
        oauth.Lifetime = 30;
        await ChooseConnectionAction(page, "connect");
        await Screen(page, "39-selected", "Selected and approved");
        oauth.Lifetime = 3600;
        oauth.Access = "seeded-unrelated";
        oauth.Registered = "registered-beta";
        await ChooseConnectionAction(page, "connect");
        var reference = await Finish();
        var tools = (await WireBackend.SendAsync(a, reference))["result"]!["tools"]!.AsArray();
        Assert.Equal(["b__read", "mynewone_a__search"], tools.Select(t => (string)t!["name"]!));
        await Bearer(a, reference, "mynewone_a__search", "seeded-independent");
        await Bearer(west, original, "a__search", "seeded-original");
        await Bearer(b, reference, "b__read", "seeded-unrelated");
        var direct = provider.AccessToken!;
        Assert.Empty((await WireBackend.SendAsync(a, direct))["result"]!["tools"]!.AsArray());
        await page.GotoAsync(Origin + "connections");
        await page.GetByRole(AriaRole.Radio, new() { Name = Proxy }).CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Review access" }).ClickAsync();
        await Screen(page, "40-limit", "Connection limit reached");
        await page.GetByText("Review mynewone", new() { Exact = true }).TapAsync();
        await page.Locator("button[value=approve]").WaitForAsync();
        await Screen(page, "45-direct", "Allow this client to use");
        await ChooseConnectionAction(page, "approve");
        await Screen(page, "46-independent", "Existing connection approved");
        await ChooseConnectionAction(page, "skip");
        await Screen(page, "47-outcome", "List tools again");
        await Bearer(a, direct, "mynewone_a__search", "seeded-independent");
        oauth.Registered = "registered-alpha";
        oauth.Refresh = _ => Task.FromResult(Refreshed());
        clock.Advance(31);
        await Bearer(b, reference, "mynewone_a__search", NextBearer);
        prompt = true;
        var step = (await Call(a, reference, name: "mynewone_a__search"))["result"];
        Assert.NotNull(step?["requestState"]);
        prompt = false;
        var stale = await page.Context.NewPageAsync();
        await OpenReview(stale);
        await ChooseConnectionAction(stale, "choose:mynewone");
        await stale.Locator("button[value=keep]").WaitForAsync();
        await Begin();
        await ChooseConnectionAction(page, "choose:default");
        await Screen(page, "41-switch", "Switch from mynewone");
        Assert.Contains("oauth:cli", await page.InnerTextAsync("main"));
        Assert.Contains("entra:", await page.InnerTextAsync("main"));
        await ChooseConnectionAction(page, "switch-approve");
        await Screen(page, "42-switched", "Switched from mynewone");
        await ChooseConnectionAction(page, "keep");
        await Finish();
        Assert.Empty((await WireBackend.SendAsync(b, direct))["result"]!["tools"]!.AsArray());
        await Bearer(a, reference, "a__search", "seeded-original");
        await Bearer(west, original, "a__search", "seeded-original");
        await Bearer(b, reference, "b__read", "seeded-unrelated");
        await Begin();
        await ChooseConnectionAction(page, "choose:mynewone");
        await ChooseConnectionAction(page, "switch-approve");
        await ChooseConnectionAction(page, "keep");
        await Finish();
        var count = target.Calls.Count();
        Assert.NotNull((await Call(a, reference, step, 2, name: "mynewone_a__search"))["error"]);
        Assert.Equal(count, target.Calls.Count());
        await Bearer(a, reference, "mynewone_a__search", NextBearer);
        await ChooseConnectionAction(stale, "keep");
        Assert.Contains("Start again", await stale.InnerTextAsync("main"));
        Assert.Equal(3, oauth.Exchanges);
        var store = right.Services.GetRequiredService<IGrantStore>();
        var catalog = await store.ChoicesAsync("cloudflare-mcp", "alpha", SearchCaller(), ":workspace", Ct);
        Assert.Equal("mynewone", catalog.Current.Name);
        Assert.Equal(1, catalog.Used);

        var fallback = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true, JavaScriptEnabled = false });
        await fallback.RouteAsync("**/art/**", route => route.AbortAsync());
        await OpenReview(fallback);
        await ChooseConnectionAction(fallback, "choose:mynewone");
        await ChooseConnectionAction(fallback, "keep");
        Assert.Contains("Kept access", await fallback.InnerTextAsync("main"));
    }

    [Fact]
    public async Task ChoiceBrowserSwitchByCreatingConfirmsImpactAndRetainsOtherAccounts()
    {
        SharedGraph();
        const string portal = "cloudflare-mcp";
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 1);
        MapSearch("""[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","allNames":true,"allowCreate":true}},{"name":"beta"}]""");
        using var oauth = new IndependentProvider { Registered = "registered-alpha", Access = "seeded-new-account" };
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        var store = left.Services.GetRequiredService<IGrantStore>();
        var user = SearchCaller();
        var direct = SearchCaller(null);
        var west = store.Open("west", "alpha", user);
        var beta = store.Open(portal, "beta", user);
        await Replace(west);
        await Replace(beta);
        var shared = (await west.ReadAsync(Ct))!;
        var unaffected = (await beta.ReadAsync(Ct))!;
        Task<ConnectionChoices> Current() => store.ChoicesAsync(portal, "alpha", user, ":workspace", Ct);
        foreach (var caller in new[] { user, direct })
        {
            var choice = (await Current()).Current;
            Assert.True(await store.Open(portal, "alpha", caller, "default", choice).ApproveAsync(shared.Generation, Ct));
        }
        var initial = (await Current()).Current;
        var previous = store.Open(portal, "alpha", user, "default", initial);
        var second = store.Open(portal, "alpha", direct, "default", initial);
        var approval = (await previous.ReadAsync(Ct))!.Approval;
        var independent = (await second.ReadAsync(Ct))!.Approval;
        Assert.NotNull(approval);
        Assert.NotNull(independent);

        await OpenReview(page);
        await ChooseConnectionAction(page, "choose:default");
        await Screen(page, "53-current", "Keep access");
        await ChooseConnectionAction(page, "cancel");
        Assert.Equal(0, await page.Locator(".summary").CountAsync());

        foreach (var deny in new[] { true, false })
        {
            await OpenReview(page);
            await Screen(page, "49-switch-name", "Review default");
            await page.GetByLabel("New connection name").FillAsync("mynewone");
            await ChooseConnectionAction(page, "create");
            await Screen(page, "50-switch-create", "Switch, allow and sign in");
            var impact = await page.InnerTextAsync(".decision");
            Assert.Contains("Switch from default", impact);
            Assert.Contains("oauth:cli", impact);
            Assert.Contains("entra:", impact);
            Assert.Contains("independently", impact);
            Assert.Equal(0, oauth.Exchanges);
            oauth.Deny = deny;
            await ChooseConnectionAction(page, "switch-connect");
            if (deny)
            {
                await Screen(page, "52-switch-denied", "Connection declined");
                Assert.Equal(initial.Stamp, (await Current()).Current.Stamp);
                Assert.Equal(0, (await Current()).Used);
                Assert.Equal(approval, (await previous.ReadAsync(Ct))!.Approval);
                Assert.Equal(independent, (await second.ReadAsync(Ct))!.Approval);
            }
            else
            {
                await Screen(page, "51-switch-success", "Switched from default");
                Assert.Equal(1, oauth.Exchanges);
                Assert.Null(await previous.ReadAsync(Ct));
                Assert.Null(await second.ReadAsync(Ct));
            }
            var summary = await page.InnerTextAsync(".summary");
            await ChooseConnectionAction(page, "cancel");
            Assert.Equal(summary, await page.InnerTextAsync(".summary"));
            Assert.Equal(shared.Approval, (await west.ReadAsync(Ct))!.Approval);
            Assert.Equal(unaffected.Approval, (await beta.ReadAsync(Ct))!.Approval);
        }

        var selected = (await Current()).Current;
        Assert.Equal("mynewone", selected.Name);
        var active = store.Open(portal, "alpha", user, "mynewone", selected);
        Assert.Equal("seeded-new-account", (await active.ReadAsync(Ct))!.Access(DateTimeOffset.UtcNow));
        Assert.False((await store.Open(portal, "alpha", direct, "mynewone", selected).ReadAsync(Ct))!.Approved);
        await page.GotoAsync(Origin + "connections");
        await Screen(page, "48-managed", "Selected mynewone");
        Assert.Equal(["alpha/mynewone", "alpha/default", "beta/default"],
            await page.Locator(".record .identity > code").AllTextContentsAsync());
        await page.GetByLabel("Manage alpha/mynewone", new() { Exact = true }).ClickAsync();
        await page.GetByLabel("Manage alpha/default", new() { Exact = true }).ClickAsync();
        Assert.Equal(2, await page.Locator("details.inspect[open]").CountAsync());
        var retained = DashboardCard(page, "alpha/default");
        await ConfirmRemoval(page, retained, "alpha/default", global: false);
        var dialog = page.GetByRole(AriaRole.Dialog);
        Assert.Contains("No approved clients or pending sign-ins on this portal", await dialog.InnerTextAsync());
        Assert.DoesNotContain("west.example.org", await dialog.InnerTextAsync());
        await page.Keyboard.PressAsync("Escape");
        await ConfirmRemoval(page, retained, "alpha/default", global: true);
        Assert.Contains("west.example.org", await dialog.InnerTextAsync());
        await page.Keyboard.PressAsync("Escape");
        await (await ConfirmRemoval(page, DashboardCard(page, "alpha/mynewone"), "alpha/mynewone", global: false)).ClickAsync();
        Assert.False((await active.ReadAsync(Ct))!.Approved);
        Assert.Equal(shared.Approval, (await west.ReadAsync(Ct))!.Approval);
        Assert.Equal(unaffected.Approval, (await beta.ReadAsync(Ct))!.Approval);
        await page.GetByLabel("Manage alpha/default").ClickAsync();
        Assert.Contains("west.example.org", await page.InnerTextAsync("main"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChoicePublicationRetainsEquivalentSelectionsAndRejectsRenamedToolsAfterRollback(bool allNames)
    {
        var bearer = await Redeem(first, await Code());
        SharedGraph();
        const string portal = "cloudflare-mcp";
        MapSearch(allNames
            ? """[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","allNames":true,"allowCreate":true}}]"""
            : """[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","names":["work"],"allowCreate":true}}]""");
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 2);
        var user = SearchCaller();
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        Task<ConnectionChoices> Current(IGrantStore store, CallerContext caller) =>
            store.ChoicesAsync(portal, "alpha", caller, ":workspace", Ct);
        GrantSnapshot live;
        ConnectionChoices.Preference selected;
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            await Replace(store.Open(portal, "alpha", user, "work", (await Current(store, user)).Current with { Creating = true }));
            selected = (await Current(store, user)).Current;
            live = (await store.Open(portal, "alpha", user, "work", selected).ReadAsync(Ct))!;
            Assert.True(live.Approved);
            if (allNames)
            {
                await Replace(store.Open("west", "alpha", other));
                var original = store.Open(portal, "alpha", other, "default", (await Current(store, other)).Current);
                Assert.True(await original.ApproveAsync((await original.InspectAsync(Ct))!.Grant!.Generation, Ct));
            }
        }
        graph.Edit("backends/alpha", backend =>
        {
            graph.Write("auth/shared", backend["auth"]!.DeepClone().AsObject());
            backend["auth"] = "shared";
        });
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        var changes = await PublishAsync(graph);
        foreach (var counts in new[] { preview.Counts, changes })
        {
            Assert.Equal(0, counts["removedSelections"]);
            Assert.Equal(0, counts["removedPermissions"]);
            Assert.Equal(0, counts["retiredGrants"]);
        }

        await using var target = new WireBackend();
        await target.StartAsync();
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var current = (await Current(store, user)).Current;
            Assert.Equal(("work", selected.Stamp), (current.Name, current.Stamp));
            var work = (await store.Open(portal, "alpha", user, "work", current).ReadAsync(Ct))!;
            Assert.Equal((live.Approval, live.Generation, live.StoredUntil, live.Deadline),
                (work.Approval, work.Generation, work.StoredUntil, work.Deadline));
            if (allNames)
            {
                var retained = (await Current(store, other)).Current;
                Assert.Equal("default", retained.Name);
                Assert.True((await store.Open(portal, "alpha", other, "default", retained).ReadAsync(Ct))!.Approved);
                Assert.True((await store.Open("west", "alpha", other).ReadAsync(Ct))!.Approved);
            }
            target.Attach(app, "alpha");
            using var http = Http(app);
            var tools = (await WireBackend.SendAsync(http, bearer))["result"]!["tools"]!.AsArray();
            Assert.Equal("work_a__search", (string)Assert.Single(tools)!["name"]!);
            Assert.NotNull((await Call(http, bearer, name: "work_a__search"))["result"]);
            Assert.Single(target.Calls);
        }

        foreach (var code in new[] { "renamed", "a" })
        {
            graph.Edit("backends/alpha", b => b["code"] = code);
            await using var app = await StartAsync(graph, provider);
            target.Attach(app, "alpha");
            using var http = Http(app);
            Assert.Empty((await WireBackend.SendAsync(http, bearer))["result"]!["tools"]!.AsArray());
            Assert.NotNull((await Call(http, bearer, name: "work_a__search"))["error"]);
            Assert.Single(target.Calls);
        }
    }

    [Fact]
    public async Task ChoicePublicationRetiresOnlyUnreachableGrantsAndNeverRestoresAuthority()
    {
        SharedGraph();
        const string portal = "cloudflare-mcp";
        const string original = """[{"name":"alpha","connection":{"mode":"selectable","id":"primary","allNames":true,"allowCreate":true}}]""";
        void Policy(string mappings) => graph.Edit("portals/" + portal, p => p["backends"] = JsonNode.Parse(mappings));
        Policy(original);
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 2);
        var user = SearchCaller();
        Task<ConnectionChoices> Current(IGrantStore store) => store.ChoicesAsync(portal, "alpha", user, ":primary", Ct);
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var current = (await Current(store)).Current;
            await Replace(store.Open(portal, "alpha", user, "mine", current with { Creating = true }));
            await Replace(store.Open("west", "alpha", user));
            var selected = (await Current(store)).Current;
            var live = store.Open(portal, "alpha", user, "mine", selected);
            var view = (await live.InspectAsync(Ct))!;
            var expected = selected with
            {
                Creating = true,
                Version = view.Grant!.Version,
                Impact = view.Portals.Single()
            };
            Assert.NotNull(await store.Open(portal, "alpha", user, "next", expected).BeginAsync("b", "v", Ct));
            Assert.Equal(2, (await Current(store)).Used);
            await database.BackupAsync(db.Database, Ct);
        }

        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 1);
        Assert.Equal(1L, (await PublishAsync(graph))["obsoleteLogins"]);
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var catalog = await Current(store);
            Assert.Equal(1, catalog.Used);
            Assert.True((await store.Open(portal, "alpha", user, "mine", catalog.Current).ReadAsync(Ct))!.Approved);
            Assert.Null(await store.Open(portal, "alpha", user, "another", catalog.Current with { Creating = true })
                .BeginAsync("b", "v", Ct));
        }
        graph.Edit("portals/west", p => p["backends"]!.AsArray().Add(JsonNode.Parse("""{"name":"alpha","connection":{"mode":"selectable","id":"other","allNames":true}}""")));
        Policy("""[{"name":"alpha","connection":{"mode":"selectable","id":"primary","names":["default"]}}]""");
        var graphAfter = graph.Load();
        Task<(string Receipt, Dictionary<string, long> Counts)> Maintain(string? receipt = null) =>
            Program.MaintainDatabaseAsync(graphAfter, graph.Secrets, graphAfter.Fingerprint, receipt, Ct);
        var preview = await Maintain();
        Assert.Equal(1L, preview.Counts["removedPermissions"]);
        Assert.Equal(1L, preview.Counts["removedSelections"]);
        Assert.Equal(0L, preview.Counts["retiredGrants"]);
        await using (var tx = await db.BeginTransactionAsync(Ct))
        {
            await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Maintain(preview.Receipt));
            await tx.RollbackAsync(Ct);
        }
        Assert.Equal(true, await Sql("SELECT pending IS NOT NULL FROM backend_auth.deployment"));
        Assert.Equal(preview.Counts, (await Maintain(preview.Receipt)).Counts);
        Policy(original);
        await PublishAsync(graph);
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var catalog = await Current(store);
            Assert.Null(catalog.Current.Name);
            Assert.Contains("mine", catalog.Available);
            Assert.False((await store.Open(portal, "alpha", user, "mine", catalog.Current).InspectAsync(Ct))!.Grant!.Approved);
            Assert.True((await store.Open("west", "alpha", user).ReadAsync(Ct))!.Approved);
        }
        Policy("[]");
        graph.Edit("portals/west", p => p["backends"] = ExampleGraph.Mappings("alpha"));
        Assert.Equal(1L, (await PublishAsync(graph))["retiredGrants"]);
        Policy(original);
        await using (var app = await StartAsync(graph, provider))
            Assert.Equal(["default"], (await Current(app.Services.GetRequiredService<IGrantStore>())).Available);

        var restored = await database.RestoreAsync(db.Database, Ct);
        await using var isolated = new Npgsql.NpgsqlConnection(restored);
        await isolated.OpenAsync(Ct);
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "invalidate-restored-state.sql"));
        await using var purge = new Npgsql.NpgsqlCommand(script, isolated);
        Assert.Equal(true, await purge.ExecuteScalarAsync(Ct));
        File.WriteAllText(Path.Combine(graph.Secrets, "oauth_database"), restored);
        await PublishAsync(graph);
        await using var reopened = await StartAsync(graph, provider);
        var reset = await Current(reopened.Services.GetRequiredService<IGrantStore>());
        Assert.Null(reset.Current.Name);
        Assert.Empty(reset.Available);
        Assert.Equal(0, reset.Used);
    }
}

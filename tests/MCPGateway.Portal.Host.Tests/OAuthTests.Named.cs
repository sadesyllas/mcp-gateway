using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task NamedConnectionsShareCredentialsOnlyAfterConsentAndRotateOnceAcrossPortals()
    {
        SharedBackends();
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = JsonNode.Parse("""
            ["search", {"backend":"search","connection":"work","prefix":"team","allow":["search"]}]
            """));
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""
            [{"backend":"search","connection":"default","prefix":"west","allow":["read"]},
            {"backend":"search","connection":"work","prefix":"office","allow":["read"]}]
            """));
        graph.Edit("backends/search", p => p["settings"]!["storageTtl"] = "00:20:00");
        var clock = new RefreshClock();
        using var oauth = new IndependentProvider
        {
            ExpectedCallback = SharedBackend,
            Revocation = RevokeEndpoint,
            Revoke = _ => Task.FromResult(Rejection(HttpStatusCode.ServiceUnavailable, "down"))
        };
        var prompt = false;
        await using var target = new WireBackend
        {
            Tools = WireBackend.ToolData("search", "read"),
            Reply = (m, _) => prompt && m.Method == "tools/call" ? Prompt(1, "state") : null
        };
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider, time: clock);
        await using var right = await StartAsync(graph, provider, time: clock);
        foreach (var app in new[] { left, right })
        {
            oauth.Attach(app);
            target.Attach(app);
        }
        using var a = Http(left);
        using var b = Http(right);
        using var west = Http(right);
        west.DefaultRequestHeaders.Host = "west.example.org";
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        context.SetDefaultTimeout(10000);
        var page = await context.NewPageAsync();

        async Task Begin(IPage tab, string origin)
        {
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            parameters["redirect_uri"] = WebRedirect;
            await tab.GotoAsync(QueryHelpers.AddQueryString(origin + "authorize", parameters));
            await tab.Locator(".decision").WaitForAsync();
        }

        async Task<string> Login(string origin, string firstAction, string secondAction)
        {
            await Begin(page, origin);
            foreach (var (name, action) in new[] { ("default", firstAction), ("work", secondAction) })
            {
                Assert.Contains("Connection " + name, await page.InnerTextAsync("main"));
                if (action is "connect" or "replace")
                {
                    oauth.Access = "seeded-" + origin.Split('/')[2] + "-" + name;
                    oauth.Lifetime = name == "default" ? 30 : 3600;
                }
                await ChooseConnectionAction(page, action);
            }
            await page.GetByRole(AriaRole.Button, new() { Name = "Finish" }).ClickAsync();
            await page.WaitForURLAsync(WebRedirect + "?*");
            var query = QueryHelpers.ParseQuery(new Uri(page.Url).Query);
            return await Redeem(origin == West ? west : b, query["code"].ToString(), Client, WebRedirect, origin + "mcp");
        }

        async Task Tools(HttpClient http, string reference, params string[] names)
        {
            var tools = (await WireBackend.SendAsync(http, reference))["result"]!["tools"]!.AsArray();
            Assert.Equal(names, tools.Select(t => (string)t!["name"]!));
        }

        async Task Bearer(HttpClient http, string reference, string tool, string expected)
        {
            Assert.NotNull((await Call(http, reference, name: tool))["result"]);
            Assert.Equal("Bearer " + expected, target.Calls.Last().Headers["Authorization"]);
        }

        // A global action from a different portal must also fence the first login.
        var cancelled = await context.NewPageAsync();
        var manual = await context.NewPageAsync();
        await Begin(cancelled, Origin);
        oauth.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = cancelled.Locator("button[value=connect]").ClickAsync();
        await oauth.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        try
        {
            await manual.GotoAsync(West + "connections");
            var disconnect = await ConfirmDisconnect(manual, "search/default");
            Assert.Contains("Sign-in pending", await manual.InnerTextAsync("main"));
            await disconnect.ClickAsync();
            Assert.Contains("Disconnected locally", await manual.InnerTextAsync("main"));
        }
        finally
        {
            oauth.Stall.SetResult();
        }
        await stalled;
        await cancelled.GetByText("Restart login", new() { Exact = false }).WaitForAsync();
        Assert.Null(await SearchGrant(right).ReadAsync(Ct));
        Assert.Empty(oauth.Revoked);
        Assert.Equal(1, oauth.Exchanges);
        oauth.Stall = null;

        var eastern = await Login(Origin, "connect", "connect");
        await Tools(a, eastern, "find__read", "find__search", "team__search");
        await Bearer(a, eastern, "find__search", $"seeded-{Host}-default");
        await Bearer(b, eastern, "team__search", $"seeded-{Host}-work");
        var western = await Login(West, "skip", "skip");
        await Tools(west, western);
        Assert.NotNull((await Call(west, western, name: "west__read"))["error"]);
        await Login(West, "approve", "approve");
        Assert.Equal(3, oauth.Exchanges);
        Assert.Equal(1, oauth.Registrations);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        await Tools(west, western, "office__read", "west__read");
        await Bearer(west, western, "office__read", $"seeded-{Host}-work");
        Assert.NotNull((await Call(west, western, name: "office__search"))["error"]);

        var before = (await SearchGrant(left).ReadAsync(Ct))!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oauth.Refresh = async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return Refreshed();
        };
        clock.Advance(31);
        var rotate = Call(west, western, name: "west__read");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        var waiter = Call(a, eastern);
        release.SetResult();
        Assert.All(await Task.WhenAll(rotate, waiter), result => Assert.NotNull(result["result"]));
        Assert.Equal(FirstRefresh, Assert.Single(oauth.Submitted));
        var after = (await SearchGrant(right).ReadAsync(Ct))!;
        Assert.Equal(before.Registration, after.Registration);
        Assert.Equal(before.Deadline, after.Deadline);
        Assert.Equal(before.StoredUntil.AddSeconds(31), after.StoredUntil);
        Assert.Equal(Rotated, after.Refresh(clock.GetUtcNow()));
        await Bearer(west, western, "west__read", NextBearer);

        var stale = await context.NewPageAsync();
        await Begin(stale, West);
        prompt = true;
        var step = (await Call(west, western, name: "west__read"))["result"];
        Assert.NotNull(step?["requestState"]);
        prompt = false;
        await page.GotoAsync(West + "connections");
        await DashboardCard(page, "search/default").Locator(".inspect summary").ClickAsync();
        var impact = await page.InnerTextAsync("main");
        Assert.Contains(Host + "\nApproved · oauth:" + Client, impact);
        Assert.Contains("west.example.org\nApproved · oauth:" + Client, impact);
        var portal = await ConfirmRemoval(page, DashboardCard(page, "search/default"), "search/default", global: false);
        var scope = await page.GetByRole(AriaRole.Dialog).InnerTextAsync();
        Assert.DoesNotContain(Host, scope);
        Assert.Contains("west.example.org", scope);
        await portal.ClickAsync();
        await Tools(west, western, "office__read");
        await Bearer(a, eastern, "find__read", NextBearer);
        await stale.Locator("button[value=keep]").ClickAsync();
        await stale.GetByText("Restart login", new() { Exact = false }).WaitForAsync();
        await Login(West, "approve", "keep");
        var count = target.Calls.Count();
        Assert.NotNull((await Call(west, western, step, 2, name: "west__read"))["error"]);
        Assert.Equal(count, target.Calls.Count());
        await Bearer(west, western, "west__read", NextBearer);

        await Begin(stale, Origin);
        await Login(West, "replace", "keep");
        await stale.Locator("button[value=keep]").ClickAsync();
        await stale.GetByText("Restart login", new() { Exact = false }).WaitForAsync();
        await Tools(a, eastern, "team__search");
        await Bearer(west, western, "west__read", "seeded-west.example.org-default");
        await page.GotoAsync(Origin + "connections");
        var card = DashboardCard(page, "search/default");
        Assert.Contains("Approved clients on this portal 0", await card.InnerTextAsync());
        var remove = await ConfirmDisconnect(page, "search/default");
        Assert.Contains("west.example.org\nApproved · oauth:" + Client, await page.GetByRole(AriaRole.Dialog).InnerTextAsync());
        await remove.ClickAsync();
        await page.GetByText("Provider revocation unavailable", new() { Exact = false }).WaitForAsync();
        Assert.Single(oauth.Revoked);
        await Tools(west, western, "office__read");
        await Tools(b, eastern, "team__search");
        await Bearer(west, western, "office__read", $"seeded-{Host}-work");
        Assert.Equal(4, oauth.Exchanges);
        Assert.Equal(1, oauth.Registrations);
    }
}

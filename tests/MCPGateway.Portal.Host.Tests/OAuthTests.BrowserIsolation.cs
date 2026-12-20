using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using MCPGateway.Grants;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private static Task<bool> CleanupPass(IServiceProvider services) =>
        services.GetServices<IHostedService>().OfType<GrantCleanup>().Single().SweepAsync(Ct);

    private static Task<HttpResponseMessage> SignOut(HttpClient client, (string Cookies, string Html) page) =>
        Send(client, "/connections", page.Cookies, new() { ["csrf"] = Field(page.Html), ["logout"] = "yes" });

    private void IsolationGraph()
    {
        SharedBackends();
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = JsonNode.Parse("""
            ["search", {"backend":"search","connection":"work","prefix":"team"}]
            """));
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"backend":"search","connection":"work"}]"""));
    }

    private async Task ConfirmGrantWaitAsync()
    {
        await WaitForGrantLocksAsync(1);
        Assert.Equal(1L, await Sql("""
            SELECT count(*) FROM pg_stat_activity a
            JOIN pg_locks l ON a.pid = l.pid AND l.locktype = 'advisory' AND l.granted
            WHERE pg_backend_pid() = ANY(pg_blocking_pids(a.pid)) AND a.query LIKE '%named_grants%'
            """));
    }

    [Fact]
    public async Task BrowserIsolationIndependentTabsFinishWhileAnotherConnectionWaits()
    {
        IsolationGraph();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        var owner = provider.UserId;
        await Replace(SearchGrant(left));
        var blockedKey = (string)(await Sql("""SELECT "Owner" FROM backend_auth.named_grants"""))!;

        async Task<(string Cookies, string Html)> Tab(string origin)
        {
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            var start = await SharedStart(a, b, QueryHelpers.AddQueryString("authorize", parameters), origin);
            var code = "seeded-code-" + Guid.NewGuid().ToString("N");
            Assert.True(provider.Codes.TryAdd(code, (provider.Challenge!, provider.Nonce!,
                origin == West ? WestProxy : Proxy, origin == West ? WestApi : Api)));
            using var receipt = await Hop(a, start.Callback.Replace("seeded-entra-code", code), start.Auth);
            using var page = await Hop(b, receipt.Headers.Location!.AbsoluteUri, start.Portal, 200);
            return (Cookies(page), await page.Content.ReadAsStringAsync(Ct));
        }

        var stalled = await Tab(Origin);
        var tabs = new List<(string Origin, string Cookies, string Html)>();
        foreach (var identity in new[] { owner, Guid.NewGuid().ToString() })
        {
            provider.UserId = identity;
            var work = left.Services.GetRequiredService<IGrantStore>().Open("atlassian-mcp", "search", SearchCaller(), "work");
            await Replace(work);
            Assert.True(await ImpactWest(right, connection: "work").ApproveAsync((await work.ReadAsync(Ct))!.Generation, Ct));
            var east = await Tab(Origin);
            using var next = await Choose(a, (east.Cookies, Field(east.Html)), identity == owner ? "keep" : "skip");
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            tabs.Add((Origin, east.Cookies + "; " + Cookies(next), await next.Content.ReadAsStringAsync(Ct)));
            var west = await Tab(West);
            tabs.Add((West, west.Cookies, west.Html));
        }

        async Task FinishTab((string Origin, string Cookies, string Html) tab)
        {
            Assert.Contains("Connection <code>work</code>", tab.Html);
            var origin = new Uri(tab.Origin).GetLeftPart(UriPartial.Authority);
            using var keepClient = Http(left);
            using var finishClient = Http(right);
            keepClient.DefaultRequestHeaders.Host = finishClient.DefaultRequestHeaders.Host = new Uri(origin).Host;
            using var kept = await Send(keepClient, BackendForm, tab.Cookies,
                new() { ["action"] = "keep", ["csrf"] = Field(tab.Html) }, origin);
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
            using var issued = await Send(finishClient, "/finish", tab.Cookies + "; " + Cookies(kept),
                new() { ["action"] = "finish", ["csrf"] = Field(await kept.Content.ReadAsStringAsync(Ct)) }, origin);
            Assert.Equal(HttpStatusCode.Redirect, issued.StatusCode);
            var query = QueryHelpers.ParseQuery(issued.Headers.Location!.Query);
            Assert.Equal(tab.Origin, query["iss"].ToString());
            await Redeem(keepClient, query["code"].ToString(), resource: tab.Origin + "mcp");
        }

        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql($"""SELECT 1 FROM backend_auth.named_grants WHERE "Owner" = '{blockedKey}' FOR UPDATE""");
        var blocked = Choose(b, (stalled.Cookies, Field(stalled.Html)), "keep");
        await ConfirmGrantWaitAsync();
        await Task.WhenAll(tabs.Select(FinishTab)).WaitAsync(TimeSpan.FromSeconds(3), Ct);
        await WaitForGrantLocksAsync(1);
        Assert.False(blocked.IsCompleted);
        await barrier.RollbackAsync(Ct);
        using var resumed = await blocked;
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Contains("Connection <code>work</code>", await resumed.Content.ReadAsStringAsync(Ct));
        await WaitForGrantLocksAsync(0);
    }

    [Fact]
    public async Task BrowserIsolationStalledGrantDoesNotQueueOtherNamesOwnersPortalsOrFinish()
    {
        IsolationGraph();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var owner = provider.UserId;
        await Replace(SearchGrant(left));
        var blockedKey = (string)(await Sql("""SELECT "Owner" FROM backend_auth.named_grants"""))!;

        async Task<IPage> Tab(string origin)
        {
            var tab = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
            tab.SetDefaultTimeout(10000);
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            parameters["redirect_uri"] = WebRedirect;
            await tab.GotoAsync(QueryHelpers.AddQueryString(origin + "authorize", parameters));
            await tab.Locator("button[value=connect]").WaitForAsync();
            return tab;
        }

        var stalled = await Tab(Origin);
        var tabs = new List<IPage>();
        foreach (var identity in new[] { owner, Guid.NewGuid().ToString() })
        {
            provider.UserId = identity;
            var work = left.Services.GetRequiredService<IGrantStore>().Open("atlassian-mcp", "search", SearchCaller(), "work");
            await Replace(work);
            Assert.True(await ImpactWest(right, connection: "work").ApproveAsync((await work.ReadAsync(Ct))!.Generation, Ct));
            var east = await Tab(Origin);
            await east.Locator(identity == owner ? "button[value=keep]" : "button[value=skip]").ClickAsync();
            tabs.Add(east);
            tabs.Add(await Tab(West));
        }

        async Task FinishTab(IPage page)
        {
            Assert.Contains("Connection work", await page.InnerTextAsync("main"));
            var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority) + "/";
            await page.Locator("button[value=keep]").ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Finish" }).ClickAsync();
            await page.WaitForURLAsync(WebRedirect + "?*");
            var query = QueryHelpers.ParseQuery(new Uri(page.Url).Query);
            Assert.Equal(origin, query["iss"].ToString());
            using var client = Http(right);
            client.DefaultRequestHeaders.Host = new Uri(origin).Host;
            await Redeem(client, query["code"].ToString(), Client, WebRedirect, origin + "mcp");
        }

        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql($"""SELECT 1 FROM backend_auth.named_grants WHERE "Owner" = '{blockedKey}' FOR UPDATE""");
        var blocked = stalled.Locator("button[value=keep]").ClickAsync();
        await ConfirmGrantWaitAsync();
        await Task.WhenAll(tabs.Select(FinishTab)).WaitAsync(TimeSpan.FromSeconds(3), Ct);
        await WaitForGrantLocksAsync(1);
        Assert.False(blocked.IsCompleted);
        await barrier.RollbackAsync(Ct);
        await blocked;
        Assert.Contains("Connection work", await stalled.InnerTextAsync("main"));
        await WaitForGrantLocksAsync(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserIsolationLogoutAndRedemptionOrderOnOneAuthorization(bool redeemFirst)
    {
        using var issued = await Finish(await Wizard());
        var code = QueryHelpers.ParseQuery(issued.Headers.Location!.Query)["code"].ToString();
        var page = await ManageAsync(first, second, Cookies(issued));
        Assert.Contains("awaiting redemption", page.Html);
        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("""SELECT 1 FROM "OpenIddictTokens" FOR UPDATE""");
        Task<HttpResponseMessage> Exchange() => Send(second, "/token", "", Redemption(code));
        var firstRequest = redeemFirst ? Exchange() : SignOut(first, page);
        await WaitForGrantLocksAsync(1);
        var secondRequest = redeemFirst ? SignOut(first, page) : Exchange();
        await WaitForGrantLocksAsync(2);
        Assert.False(await CleanupPass(two.Services));
        await barrier.RollbackAsync(Ct);
        using var logout = await (redeemFirst ? secondRequest : firstRequest);
        using var exchange = await (redeemFirst ? firstRequest : secondRequest);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(redeemFirst ? HttpStatusCode.OK : HttpStatusCode.BadRequest, exchange.StatusCode);
        if (redeemFirst)
            await Both(JsonNode.Parse(await exchange.Content.ReadAsStringAsync(Ct))!["access_token"]!.ToString(), HttpStatusCode.Unauthorized);
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Status" = 'valid'"""));
        Assert.Equal("revoked", await Sql("""SELECT "Status" FROM "OpenIddictAuthorizations" """));
        using var replay = await Exchange();
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        await WaitForGrantLocksAsync(0);
    }

    [Fact]
    public async Task BrowserIsolationLogoutDuringCodeInsertRollsBackBeforeRedirect()
    {
        using var session = await Finish(await Wizard());
        var page = await ManageAsync(first, second, Cookies(session));
        var pending = await Wizard();
        await using var barrier = await BlockTokenInsert();
        var issuing = Finish(pending);
        await WaitForGrantLocksAsync(1);
        Assert.False(await CleanupPass(two.Services));
        using var logout = await SignOut(second, page).WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        await barrier.RollbackAsync(Ct);
        using var refused = await issuing;
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Null(refused.Headers.Location);
        Assert.Contains("Restart login", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" """));
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
        using var replay = await Finish(pending);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task BrowserIsolationLogoutBypassesStalledWithdrawalAndCancelsItAtCommit()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var page = await ManageAsync(pair.A, pair.B, pair.Session);
        var tab = await Consent(pair.B, pair.A);
        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
        var withdrawal = Choose(pair.A, tab, "withdraw");
        await WaitForGrantLocksAsync(1);
        Assert.False(await CleanupPass(pair.Right.Services));
        using var logout = await SignOut(pair.B, page).WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        await barrier.RollbackAsync(Ct);
        using var stale = await withdrawal;
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(pair.Original.Approval, (await pair.Grant.ReadAsync(Ct))!.Approval);
        await List(pair.A, pair.Reference, HttpStatusCode.Unauthorized);
        await WaitForGrantLocksAsync(0);
    }

    [Fact]
    public async Task BrowserIsolationKeepTracksConsentAcrossRotationWithoutRewritingPermissions()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var tab = await Consent(pair.A, pair.B);
        var secondTab = await Consent(pair.B, pair.A);
        var disconnect = await Consent(pair.A, pair.B);
        var replace = await Connect(pair.A, pair.B, pair.Provider);
        pair.Provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Provider.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Send(pair.B, replace.Path, replace.Cookies);
        await pair.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        try
        {
            pair.Clock.Advance(61);
            pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
            Assert.NotNull((await Call(pair.A, pair.Reference))["result"]);
            var version = (await pair.Grant.ReadAsync(Ct))!;
            Assert.NotEqual(pair.Original.Version, version.Version);
            Assert.False(version.RefreshPending);
            var before = await Sql("SELECT xmin::text FROM backend_auth.named_grants");
            var keeps = await Task.WhenAll(Choose(pair.A, tab, "keep"), Choose(pair.B, tab, "keep"), Choose(pair.A, secondTab, "keep"));
            Assert.Equal(2, keeps.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Single(keeps, r => r.StatusCode == HttpStatusCode.BadRequest);
            foreach (var response in keeps)
                response.Dispose();
            Assert.Equal(before, await Sql("SELECT xmin::text FROM backend_auth.named_grants"));
            using var refused = await Choose(pair.B, disconnect, "disconnect");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        finally
        {
            pair.Provider.Stall.SetResult();
        }
        using var late = await pending;
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Empty(pair.Provider.Revoked);
        var live = (await pair.Grant.ReadAsync(Ct))!;
        Assert.Equal(pair.Original.Approval, live.Approval);
        Assert.Equal(NextBearer, live.Access(pair.Now));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
    }

    private async Task<Npgsql.NpgsqlTransaction> BlockTokenInsert()
    {
        await Sql("""
            CREATE FUNCTION stall_code() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock(88912); RETURN NEW; END $$;
            CREATE TRIGGER pause_code BEFORE INSERT ON "OpenIddictTokens"
            FOR EACH ROW EXECUTE FUNCTION stall_code();
            """);
        var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("SELECT pg_advisory_xact_lock(88912)");
        return barrier;
    }

    [Theory]
    [InlineData("withdraw", true)]
    [InlineData("withdraw", false)]
    [InlineData("remove-portal", true)]
    [InlineData("remove-portal", false)]
    [InlineData("disconnect", true)]
    [InlineData("disconnect", false)]
    [InlineData("cleanup", true)]
    [InlineData("cleanup", false)]
    [InlineData("refresh", true)]
    [InlineData("refresh", false)]
    [InlineData("replace", true)]
    [InlineData("replace", false)]
    public async Task BrowserIsolationCodeAndReferenceConveyOnlyCurrentAccess(string change, bool beforeCode)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var tab = await Consent(pair.A, pair.B);
        using var step = await Choose(pair.A, tab, "keep");
        var csrf = Field(await step.Content.ReadAsStringAsync(Ct));
        var cookies = tab.Cookies + "; " + Cookies(step);
        var other = await Consent(pair.B, pair.A);
        Task<HttpResponseMessage> Submit(string action) =>
            Send(pair.A, "/finish", cookies, new() { ["action"] = action, ["csrf"] = csrf });

        // Position just before the grant deadline so the one-minute portal code
        // stays live while backend access changes during the blocked insert.
        if (change == "cleanup")
            pair.Clock.Advance(296);
        else if (change == "refresh")
            pair.Clock.Advance(56);

        async Task ChangeAsync()
        {
            switch (change)
            {
                case "cleanup":
                    pair.Clock.Advance(5);
                    Assert.False(await CleanupPass(pair.Right.Services));
                    Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
                    break;
                case "refresh":
                    pair.Clock.Advance(5);
                    pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
                    Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
                    Assert.Single(pair.Provider.Submitted);
                    break;
                case "replace":
                    pair.Provider.Access = NextBearer;
                    var callback = await Connect(pair.A, pair.B, pair.Provider);
                    using (var response = await Send(pair.B, callback.Path, callback.Cookies))
                        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                    using (var repeated = await Send(pair.A, callback.Path, callback.Cookies))
                        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
                    Assert.Equal(2, pair.Provider.Exchanges);
                    break;
                default:
                    using (var response = await Choose(pair.B, other, change))
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    break;
            }
        }

        // Pause inside OpenIddict before publishing either the code or the reference.
        // Backend consent is independent of the portal session in either order.
        await using var barrier = beforeCode ? await BlockTokenInsert() : null;
        var issuing = Submit("finish");
        if (barrier != null)
        {
            await WaitForGrantLocksAsync(1);
            using var cancel = await Submit("cancel");
            Assert.Equal(HttpStatusCode.BadRequest, cancel.StatusCode);
            await ChangeAsync().WaitAsync(TimeSpan.FromSeconds(2), Ct);
            await barrier.RollbackAsync(Ct);
        }
        using var issued = await issuing;
        Assert.Equal(HttpStatusCode.Redirect, issued.StatusCode);
        var code = QueryHelpers.ParseQuery(issued.Headers.Location!.Query)["code"].ToString();
        await using var redeemBarrier = !beforeCode ? await BlockTokenInsert() : null;
        var redeeming = Redeem(pair.A, code);
        if (redeemBarrier != null)
        {
            await WaitForGrantLocksAsync(1);
            await ChangeAsync().WaitAsync(TimeSpan.FromSeconds(2), Ct);
            await redeemBarrier.RollbackAsync(Ct);
        }
        var reference = await redeeming;
        var live = await pair.Grant.ReadAsync(Ct);
        Assert.False(live?.RefreshPending ?? false);
        var tools = (await WireBackend.SendAsync(pair.B, reference))["result"]!["tools"]!.AsArray();
        if (change is "refresh" or "replace")
        {
            Assert.Single(tools);
            Assert.Equal(NextBearer, live!.Access(pair.Now));
            Assert.Equal(change == "replace", live.Generation != pair.Original.Generation);
        }
        else
        {
            Assert.Empty(tools);
            Assert.Null(live?.Approval);
        }
        using var replay = await Submit("finish");
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        await WaitForGrantLocksAsync(0);
    }

    [Fact]
    public async Task BrowserIsolationLogoutConflictPreservesTicketAndSessionUntilSuccessfulRetry()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var pending = await Connect(pair.A, pair.B, pair.Provider);
        var page = await ManageAsync(pair.B, pair.A, pair.Session);
        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("SELECT 1 FROM backend_auth.logins FOR UPDATE");
        using var busy = await SignOut(pair.A, page).WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        Assert.False(busy.Headers.Contains("Set-Cookie"));
        await barrier.RollbackAsync(Ct);
        Assert.Single((await WireBackend.SendAsync(pair.B, pair.Reference))["result"]!["tools"]!.AsArray());
        using var retry = await SignOut(pair.B, page);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        await List(pair.A, pair.Reference, HttpStatusCode.Unauthorized);
        using var stale = await Send(pair.A, pending.Path, pending.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(1, pair.Provider.Exchanges);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
    }

    [Fact]
    public async Task BrowserIsolationRecreatedApprovalCannotSatisfyKeep()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var stale = await Consent(pair.A, pair.B);
        var generation = pair.Original.Generation;
        Assert.True(await pair.Grant.WithdrawAsync(generation, Ct));
        Assert.True(await pair.Grant.ApproveAsync(generation, Ct));
        var fresh = (await pair.Grant.ReadAsync(Ct))!.Approval;
        Assert.NotEqual(pair.Original.Approval, fresh);
        using var rejected = await Choose(pair.A, stale, "keep");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(fresh, (await pair.Grant.ReadAsync(Ct))!.Approval);
    }

    [Fact]
    public async Task BrowserIsolationExpiryDuringReferenceInsertRollsBackBeforeResponse()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var tab = await Consent(pair.A, pair.B);
        using var step = await Choose(pair.A, tab, "keep");
        using var finish = await Send(pair.B, "/finish", tab.Cookies + "; " + Cookies(step),
            new() { ["action"] = "finish", ["csrf"] = Field(await step.Content.ReadAsStringAsync(Ct)) });
        var code = QueryHelpers.ParseQuery(finish.Headers.Location!.Query)["code"].ToString();
        await using var barrier = await BlockTokenInsert();
        var issuing = Send(pair.A, "/token", "", Redemption(code));
        await WaitForGrantLocksAsync(1);
        pair.Clock.Advance(61);
        await barrier.RollbackAsync(Ct);
        using var stale = await issuing;
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.DoesNotContain("access_token", await stale.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Type" LIKE '%access_token'"""));
        using var replay = await Send(pair.B, "/token", "", Redemption(code));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task BrowserIsolationBlockedGrantTimesOutWithoutAWriteOrReplay()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var tab = await Consent(pair.A, pair.B);
        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
        var waiting = Choose(pair.A, tab, "withdraw");
        await WaitForGrantLocksAsync(1);
        using var unavailable = await waiting.WaitAsync(TimeSpan.FromSeconds(8), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.True(unavailable.Headers.CacheControl!.NoStore);
        await WaitForGrantLocksAsync(0);
        await barrier.RollbackAsync(Ct);
        Assert.Equal(pair.Original.Approval, (await pair.Grant.ReadAsync(Ct))!.Approval);
        using var replay = await Choose(pair.B, tab, "withdraw");
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }
}

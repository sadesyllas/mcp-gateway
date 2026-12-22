using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    // Use the east callback origin so the existing east browser helpers can drive
    // both management and consent. The second replica changes west independently.
    private void ImpactGraph(int replica)
    {
        if (replica != 1)
            return;
        SharedLogin();
        graph.Edit("defaults", f => f["callbackOrigin"] = Origin.TrimEnd('/'));
        graph.Edit("portals/west", west =>
        {
            west["backends"] = JsonNode.Parse("""[{"name":"search"},{"name":"search","connection":"work"}]""");
            var clients = west["clients"]!["registered"]!.AsArray();
            graph.Edit("clients/cli", c => graph.Write("clients/colliding", c));
            graph.Edit("clients/colliding", c => c["clientId"] = Proxy);
            clients.Add("colliding");
        });
    }

    private IBackendGrant ImpactWest(WebApplication app, string client = Client, string connection = "default") =>
        app.Services.GetRequiredService<IGrantStore>().Open("west", "search", SearchCaller(client) with
        {
            ApiAudience = Guid.Parse(WestApi),
            EntraApplicationId = Guid.Parse(WestProxy)
        }, connection);

    private static Task<HttpResponseMessage> RemoveFromPage(HttpClient http, (string Cookies, string Html) page, string action) =>
        Choose(http, (page.Cookies, Field(page.Html.Split(BackendForm).Last())), action);

    [Theory]
    [InlineData("switch-tab")]
    [InlineData("same-account")]
    [InlineData("switch-independent")]
    public async Task ImpactDelayedDisconnectOnlyPublishesForCurrentBrowserAccount(string scenario)
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        await pair.StartAsync();
        await using var ingress = await AlternatingIngress(pair.A, pair.B);
        await using var endpoints = await BrowserEndpoints(pair.Provider);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        var page = await context.NewPageAsync();
        var tab = scenario == "switch-independent"
            ? await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true }) : await page.Context.NewPageAsync();
        await page.GotoAsync(Origin + "connections");
        Assert.Equal(0, await page.GetByRole(AriaRole.Radio).CountAsync());
        var grant = pair.Grant;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Provider.Revoke = async ct =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return new(HttpStatusCode.OK);
        };
        var completed = (await ConfirmDisconnect(page, "search/default")).ClickAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        try
        {
            await List(pair.B, provider.AccessToken!, HttpStatusCode.OK);
            if (scenario != "same-account")
                provider.UserId = Guid.NewGuid().ToString();
            await tab.GotoAsync(Origin + "connections");
            Assert.Equal("Your connections", await tab.InnerTextAsync("h1"));
            Assert.Equal(scenario == "same-account" ? 1 : 0, await tab.GetByRole(AriaRole.Radio).CountAsync());
        }
        finally
        {
            release.TrySetResult();
            await completed;
        }
        var result = await page.InnerTextAsync("main");
        Assert.Contains("Provider accepted revocation", result);
        if (scenario == "switch-tab")
        {
            Assert.Equal("Access updated", await page.InnerTextAsync("h1"));
            Assert.Equal(0, await page.Locator("form").CountAsync());
            foreach (var hidden in new[] { "oauth:cli", Proxy, "search/default", "Your connections" })
                Assert.DoesNotContain(hidden, result);
        }
        else
        {
            Assert.Contains("search/default", result);
            Assert.Contains("oauth:cli", result);
            Assert.True(await page.GetByRole(AriaRole.Radio, new() { Name = Proxy }).IsVisibleAsync());
        }
        Assert.Null(await grant.ReadAsync(Ct));
        Assert.Single(pair.Provider.Revoked);
    }

    [Fact]
    public async Task ImpactCommittedDisconnectCanPublishAfterTheRemovedGrantDeadline()
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        await pair.StartAsync();
        var page = await ManageAsync(pair.A, pair.B);
        pair.Clock.Advance(298);
        pair.Provider.Revoke = _ =>
        {
            pair.Clock.Advance(4);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };
        using var result = await RemoveFromPage(pair.A, page, "disconnect");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var html = await result.Content.ReadAsStringAsync(Ct);
        foreach (var text in new[] { "Your connections", "search/default", "oauth:cli", "Provider accepted revocation" })
            Assert.Contains(text, html);
        Assert.True(pair.Now > pair.Original.StoredUntil);
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        using var replay = await RemoveFromPage(pair.B, page, "disconnect");
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Single(pair.Provider.Revoked);
    }

    [Theory]
    [InlineData("remove-portal", false)]
    [InlineData("disconnect", false)]
    [InlineData("disconnect", true)]
    public async Task ImpactStaleRemovalPreservesAdditionalApprovalsAndFreshConfirmationWorks(string action, bool reapprove)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync(configure: ImpactGraph);
        var generation = pair.Original.Generation;
        var direct = SearchGrant(pair.Right, null);
        var west = ImpactWest(pair.Right);
        var work = ImpactWest(pair.Right, connection: "work");
        var added = action == "remove-portal" ? direct : west;
        if (reapprove)
            Assert.True(await added.ApproveAsync(generation, Ct));
        var old = await ManageAsync(pair.A, pair.B);
        if (reapprove)
            Assert.True(await added.WithdrawAsync(generation, Ct));
        Assert.True(await added.ApproveAsync(generation, Ct));
        using var rejected = await RemoveFromPage(pair.A, old, action);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("Restart login", await rejected.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain("Your connections", await rejected.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain("<form", await rejected.Content.ReadAsStringAsync(Ct));
        Assert.Empty(pair.Provider.Revoked);
        Assert.True((await added.ReadAsync(Ct))!.Approved);
        Assert.True((await pair.Grant.ReadAsync(Ct))!.Approved);

        var fresh = await ManageAsync(pair.B, pair.A);
        Assert.Contains(action == "remove-portal" ? "entra:" + Proxy : "west.example.org</strong><bdi>Approved · oauth:" + Client, fresh.Html);
        await Replace(work);
        if (action == "remove-portal")
            Assert.True(await west.ApproveAsync(generation, Ct));
        using var accepted = await RemoveFromPage(pair.B, fresh, action);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var html = await accepted.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Your connections", html);
        var notice = html.Split("class=overview").First();
        Assert.Contains(action == "remove-portal" ? "entra:" + Proxy : "west.example.org", notice);
        using var replay = await RemoveFromPage(pair.A, fresh, action);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.DoesNotContain("<form", await replay.Content.ReadAsStringAsync(Ct));
        Assert.True((await work.ReadAsync(Ct))!.Approved);
        if (action == "remove-portal")
        {
            Assert.DoesNotContain("west.example.org", notice);
            Assert.Contains("west.example.org</strong><bdi>Approved", html);
            Assert.False((await direct.ReadAsync(Ct))!.Approved);
            Assert.False((await pair.Grant.ReadAsync(Ct))!.Approved);
            Assert.True((await west.ReadAsync(Ct))!.Approved);
            // A new one-use form is bound to the dashboard's current scope.
            Assert.NotEqual(Field(fresh.Html), Field(html));
            using var next = await RemoveFromPage(pair.A, (fresh.Cookies + "; " + Cookies(accepted), html), "disconnect");
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            Assert.Null(await west.ReadAsync(Ct));
        }
        else
            Assert.Null(await west.ReadAsync(Ct));
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("expiry")]
    [InlineData("unavailable")]
    public async Task ImpactCompletedDisconnectWithholdsDashboardAfterRevocationWait(string change)
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        await pair.StartAsync();
        var page = await ManageAsync(pair.A, pair.B, pair.Session);
        pair.Provider.Revoke = async ct =>
        {
            Assert.Null(await pair.Grant.ReadAsync(ct));
            if (change == "logout")
            {
                using var logout = await SignOut(pair.B, page);
                Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            }
            else if (change == "expiry")
                pair.Clock.Advance(601);
            else
                await Sql("""ALTER TABLE "Interactions" RENAME TO inaccessible""");
            return new(HttpStatusCode.OK);
        };
        using var result = await RemoveFromPage(pair.A, page, "disconnect");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var html = await result.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Disconnected locally", html);
        Assert.Contains("Provider accepted revocation", html);
        foreach (var hidden in new[] { "Your connections", "search/default", "oauth:", "Portal sessions", "<form" })
            Assert.DoesNotContain(hidden, html);
        Assert.Empty(Cookies(result));
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        Assert.Single(pair.Provider.Revoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImpactLostAuthorityAtDashboardPublicationRollsBackFormsOnly(bool expiry)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var page = await ManageAsync(pair.A, pair.B, pair.Session);
        const string forms = """SELECT count(*) FROM "Interactions" WHERE "Payload" <> ''""";
        var before = (long)(await Sql(forms))!;
        await using var barrier = await BlockBrowserWrite(false);
        var pending = RemoveFromPage(pair.A, page, "remove-portal");
        await WaitForGrantLocksAsync(1);
        Assert.False((await pair.Grant.ReadAsync(Ct))!.Approved);
        if (expiry)
            pair.Clock.Advance(601);
        else
            Assert.Equal(1, await Sql("""DELETE FROM "Interactions" WHERE "Id" LIKE 'dashboard:%' RETURNING 1"""));
        await barrier.CommitAsync(Ct);
        using var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Access removed for all clients", html);
        Assert.DoesNotContain("Your connections", html);
        Assert.DoesNotContain("<form", html);
        Assert.Empty(Cookies(response));
        Assert.Equal(before - 1, await Sql(forms));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImpactReplacementRechecksNewApprovalOrPendingClientAfterExchange(bool pending)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync(configure: ImpactGraph);
        var west = ImpactWest(pair.Right);
        var generation = pair.Original.Generation;
        if (pending)
            Assert.True(await west.ApproveAsync(generation, Ct));
        var tab = await Connect(pair.A, pair.B, pair.Provider);
        pair.Provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Provider.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = Send(pair.A, tab.Path, tab.Cookies);
        await pair.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        try
        {
            if (pending)
                Assert.NotNull(await west.BeginAsync("west", "seeded-verifier", Ct));
            else
                Assert.True(await west.ApproveAsync(generation, Ct));
        }
        finally
        {
            pair.Provider.Stall.SetResult();
        }
        using var rejected = await exchange;
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(generation, (await pair.Grant.ReadAsync(Ct))!.Generation);
        Assert.True((await west.ReadAsync(Ct))!.Approved);
        Assert.Equal(pending, (await west.InspectAsync(Ct))!.LoginPending);
        var fresh = await Connect(pair.B, pair.A, pair.Provider);
        using var accepted = await Send(pair.B, fresh.Path, fresh.Cookies);
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.NotEqual(generation, (await pair.Grant.ReadAsync(Ct))!.Generation);
        Assert.False((await west.ReadAsync(Ct))!.Approved);
        Assert.False((await west.InspectAsync(Ct))!.LoginPending);
        Assert.Equal(3, pair.Provider.Exchanges);
    }

    [Fact]
    public async Task ImpactShowsPendingClientsAcrossPortalsUntilCancelledExpiredOrSuperseded()
    {
        BackendGraph();
        ImpactGraph(1);
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        await using (var left = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        await using (var right = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            using var a = Http(left);
            using var b = Http(right);
            var east = SearchGrant(left, null);
            var west = ImpactWest(right, Proxy);
            Assert.NotNull(await east.BeginAsync("east", "seeded-east", Ct));
            var old = await ManageAsync(a, b);
            Assert.NotNull(await west.BeginAsync("west", "seeded-west", Ct));
            using var rejected = await RemoveFromPage(a, old, "disconnect");
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

            var page = await ManageAsync(b, a);
            var tab = await Begin(a, provider, Client);
            using var consent = await Send(b, tab.Path, tab.Cookies);
            foreach (var html in new[] { page.Html, await consent.Content.ReadAsStringAsync(Ct) })
            {
                Assert.Contains(Host + "</strong><bdi>No approved clients</bdi><bdi>Sign-in pending for entra:" + Proxy, html);
                Assert.Contains("west.example.org</strong><bdi>No approved clients</bdi><bdi>Sign-in pending for oauth:" + Proxy, html);
                Assert.DoesNotContain("seeded-", html);
            }
            Assert.Equal(false, await Sql($"""
                SELECT EXISTS (SELECT FROM backend_auth.logins WHERE "Id" LIKE '%{Proxy}%'
                    OR encode("Payload", 'escape') LIKE '%{Proxy}%')
                """));
            Assert.True(await west.CancelLoginsAsync(Ct));
            var remaining = (await ManageAsync(a, b)).Html;
            Assert.DoesNotContain("oauth:" + Proxy, remaining);
            Assert.Contains("entra:" + Proxy, remaining);
            await Sql("""UPDATE backend_auth.logins SET "ExpiresAt" = clock_timestamp()""");
            Assert.DoesNotContain("Sign-in pending", (await ManageAsync(b, a)).Html);
            Assert.NotNull(await east.BeginAsync("east", "seeded-other", Ct));
            await Replace(west);
            var replaced = (await ManageAsync(a, b)).Html;
            Assert.DoesNotContain("Sign-in pending", replaced);
            Assert.Contains("west.example.org</strong><bdi>Approved · oauth:" + Proxy, replaced);

            var stale = await ManageAsync(a, b);
            Assert.NotNull(await west.BeginAsync("west", "seeded-replace", Ct));
            using var refused = await RemoveFromPage(b, stale, "disconnect");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            using var portalOnly = await RemoveFromPage(a, await ManageAsync(b, a), "remove-portal");
            Assert.Equal(HttpStatusCode.OK, portalOnly.StatusCode);
            var replacement = await ManageAsync(b, a);
            Assert.Contains("oauth:" + Proxy + "</bdi><bdi>Sign-in pending for oauth:" + Proxy, replacement.Html);
            using var removed = await RemoveFromPage(a, replacement, "disconnect");
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            var result = await removed.Content.ReadAsStringAsync(Ct);
            Assert.Contains("west.example.org", result);
            Assert.Contains("oauth:" + Proxy, result);
            Assert.DoesNotContain("Sign-in pending", result);
            Assert.False((await west.InspectAsync(Ct))!.LoginPending);
            Assert.Null(await west.ReadAsync(Ct));
        }
        Assert.Contains("Withdraw", receiver.Raw);
        Assert.Contains("Disconnect", receiver.Raw);
        foreach (var marker in new[] { "seeded-", "oauth:" + Proxy, "entra:" + Proxy })
            Assert.DoesNotContain(marker, receiver.Raw);
    }
}

using System.Net;
using MCPGateway.Grants;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task AdmissionBoundsSharedRoutingBeforePortalSelection()
    {
        SharedBackends();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        var valid = await SharedStart(a, b);
        // Drive one real cleanup pass without overlapping its scheduled loop.
        var worker = right.Services.GetServices<IHostedService>().OfType<GrantCleanup>().Single();
        await worker.StopAsync(Ct);
        await using var hold = await db.BeginTransactionAsync(Ct);
        await Sql("""LOCK TABLE "Interactions" IN ACCESS EXCLUSIVE MODE""");
        var cleanup = worker.SweepAsync(Ct);
        var unknown = SharedReturn + "?code=seeded-code&state=" + new string('A', 43);
        var lookups = Enumerable.Range(0, 8).Select(_ => Hop(a, unknown, "", 400)).ToArray();
        // Observe the eight routing reads and a blocked cleanup batch together.
        // Cleanup selects rows for update before deleting them.
        const string waiting = """
            SELECT count(DISTINCT pid) FILTER (WHERE mode = 'AccessShareLock') = 8
                AND bool_or(mode IN ('RowShareLock', 'RowExclusiveLock'))
            FROM pg_locks
            WHERE locktype = 'relation' AND NOT granted
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                AND relation = '"Interactions"'::regclass
            """;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        while (await Sql(waiting) is not true)
            await Task.Delay(10, timeout.Token);
        await AssertRefused(Hop(a, valid.Callback, valid.Auth, 429));
        Assert.Equal(0, provider.Exchanges);
        await hold.RollbackAsync(Ct);
        await cleanup;
        foreach (var response in await Task.WhenAll(lookups))
            response.Dispose();
        using var accepted = await Hop(b, valid.Callback, valid.Auth);
        using var replay = await Hop(a, valid.Callback, valid.Auth, 400);
        Assert.Equal(1, provider.Exchanges);
    }

    [Fact]
    public async Task AdmissionPreservesHandoffsAndSignOutWhileSharedConnectionsStall()
    {
        SharedBackends();
        AddFixedBackend();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend };
        await using var target = new WireBackend();
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        foreach (var app in new[] { left, right })
        {
            target.Attach(app);
            target.Attach(app, "issues");
            oauth.Attach(app);
        }
        using var a = Http(left);
        using var b = Http(right);

        async Task<(string Url, string Cookies)> Resume(bool management, string origin = Origin)
        {
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            var start = await SharedStart(a, b, management ? "connections" :
                QueryHelpers.AddQueryString("authorize", parameters), origin);
            var url = start.Callback;
            if (origin == West)
            {
                var code = "seeded-code-" + Guid.NewGuid().ToString("N");
                Assert.True(provider.Codes.TryAdd(code, (provider.Challenge!, provider.Nonce!, WestProxy, WestApi)));
                url = url.Replace("seeded-entra-code", code);
            }
            using var callback = await Hop(b, url, start.Auth);
            return (callback.Headers.Location!.AbsoluteUri, start.Portal);
        }

        async Task<(string Cookies, string Csrf)> Tab()
        {
            var wizard = await Resume(false);
            using var page = await Hop(a, wizard.Url, wizard.Cookies, 200);
            return (Cookies(page), Field(await page.Content.ReadAsStringAsync(Ct)));
        }

        // An unrelated signed-in user can still make reference requests.
        var login = await Tab();
        using var skipped = await Choose(b, login, "skip");
        var session = "";
        var token = await CompleteLogin(a, skipped, login.Cookies, session: cookie => session = cookie);
        var management = await Resume(true);
        var browser = management.Cookies + "; " + session;
        using var page = await Hop(b, management.Url, browser, 200);
        var logout = (Cookies(page) + "; " + session, await page.Content.ReadAsStringAsync(Ct));
        Assert.Contains("Sign out", logout.Item2);

        provider.UserId = Guid.NewGuid().ToString();
        var pending = await BackendStart(a, b, oauth);
        provider.UserId = Guid.NewGuid().ToString();
        var grant = SearchGrant(left);
        await Replace(grant);
        var generation = (await grant.ReadAsync(Ct))!.Generation;
        Assert.True(await ImpactWest(right).ApproveAsync(generation, Ct));
        Assert.True(await SearchGrant(right, null).ApproveAsync(generation, Ct));
        var keeps = new List<(string Cookies, string Csrf)>();
        var pages = new List<(string Url, string Cookies)>();
        for (var i = 0; i < 4; i++)
        {
            keeps.Add(await Tab());
            pages.Add(await Resume(true));
        }
        var direct = provider.AccessToken!;
        var west = await Resume(true, West);
        provider.UserId = Guid.NewGuid().ToString();
        var entra = await SharedStart(a, b);
        var exchanges = provider.Exchanges;

        await using var hold = await db.BeginTransactionAsync(Ct);
        await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
        var actions = keeps.Select(tab => Choose(a, tab, "keep")).ToArray();
        var reads = pages.Select(tab => Hop(a, tab.Url, tab.Cookies, 200)).ToArray();
        var otherPortal = Hop(b, west.Url, west.Cookies, 200);
        var call = WireBackend.SendAsync(a, direct, Managed);
        await WaitForGrantLocksAsync(10);

        await AssertRefused(SignOut(a, logout));
        await AssertRefused(Hop(a, entra.Callback, entra.Auth, 429));
        Assert.Equal(exchanges, provider.Exchanges);
        using var resumed = await Hop(b, entra.Callback, entra.Auth);
        using var replay = await Hop(b, entra.Callback, entra.Auth, 400);
        Assert.Equal(exchanges + 1, provider.Exchanges);
        var url = resumed.Headers.Location!.AbsoluteUri;
        await AssertRefused(Hop(a, url, entra.Portal, 429));
        using var accepted = await Hop(b, url, entra.Portal, 200);
        using var used = await Hop(b, url, entra.Portal, 400);

        await AssertRefused(Hop(a, pending.Callback, pending.Auth, 429));
        using var received = await Hop(b, pending.Callback, pending.Auth);
        using var duplicate = await Hop(b, pending.Callback, pending.Auth, 400);
        var resume = received.Headers.Location!.AbsoluteUri;
        await AssertRefused(Hop(a, resume, pending.Portal, 429));
        Assert.Equal(0, oauth.Exchanges);
        using var exchanged = await Hop(b, resume, pending.Portal);
        using var repeated = await Hop(b, resume, pending.Portal, 400);
        await AssertRefused(Receipt(a, exchanged, pending.Portal));
        using var receipt = await Receipt(b, exchanged, pending.Portal);
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        using var again = await Receipt(b, exchanged, pending.Portal);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(1, oauth.Exchanges);

        Assert.NotNull((await WireBackend.SendAsync(a, token, discover: true))["result"]);
        Assert.NotNull((await WireBackend.SendAsync(a, token, Fixed))["result"]);
        Assert.Equal("MCPGateway ready", await a.GetStringAsync("/health/ready", Ct));
        await WaitForGrantLocksAsync(10);
        await hold.RollbackAsync(Ct);
        foreach (var response in await Task.WhenAll(actions.Concat(reads).Append(otherPortal)))
        {
            using (response)
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.NotNull((await call)["result"]);
        Assert.Equal(2, target.Calls.Count());
        using var signedOut = await SignOut(b, logout);
        Assert.Equal(HttpStatusCode.OK, signedOut.StatusCode);
        using var replayLogout = await SignOut(a, logout);
        Assert.Equal(HttpStatusCode.BadRequest, replayLogout.StatusCode);
        await WireBackend.SendAsync(a, token, Fixed, expected: HttpStatusCode.Unauthorized);
        await WaitForGrantLocksAsync(0);
    }
}

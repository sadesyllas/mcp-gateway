using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private void AddHealthyBackend()
    {
        File.Copy(Path.Combine(graph.Root, "backends/search.json"), Path.Combine(graph.Root, "backends/healthy.json"));
        graph.Edit("backends/healthy", b =>
        {
            b["id"] = "healthy";
            b["code"] = "healthy";
            b["endpoint"] = "https://healthy.example.org/mcp";
            b["auth"]!["issuer"] = "https://healthy.example.org";
        });
        graph.Edit("portals/cloudflare-mcp", p => p["backends"]!.AsArray().Add("healthy"));
    }

    private static async Task AssertRefused(Task<HttpResponseMessage> request)
    {
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Null(response.Headers.Location);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AdmissionIsolatesBrowserAndMcpWorkOnOneBackend(bool grantLock, bool browserFirst)
    {
        var identities = Enumerable.Range(0, 16).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var users = new List<string>();
        foreach (var identity in identities.Take(grantLock ? 2 : 16))
        {
            provider.UserId = identity;
            users.Add(await Redeem(first, await Code()));
        }
        provider.UserId = Guid.NewGuid().ToString();
        var reference = await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        var independent = provider.UserId;
        BackendGraph();
        AddFixedBackend();
        graph.Edit("backends/search", b =>
        {
            b["auth"]!["registration"] = "preRegistered";
            b["auth"]!["clientId"] = "controlled-client";
        });
        AddHealthyBackend();

        var clock = new RefreshClock();
        using var oauth = new IndependentProvider { Refresh = _ => Task.FromResult(Refreshed()) };
        await using var target = new WireBackend();
        await target.StartAsync();
        await using var app = await StartAsync(graph, provider, time: clock);
        foreach (var id in new[] { "issues", "search", "healthy" })
            target.Attach(app, id);
        oauth.Attach(app);
        using var client = Http(app);
        var portal = graph.Load().Portals[Host];
        var registration = await app.Services.GetRequiredService<Backends.BackendOAuth>()
            .DiscoverAsync(portal, portal.Backends.Single(b => b.Id == "search"), Ct);
        var pages = new List<(string Cookies, string Csrf)>();
        for (var i = 0; i < 16; i++)
        {
            provider.UserId = identities[i];
            if (grantLock)
            {
                await Replace(SearchGrant(app));
            }
            else
            {
                var grant = SearchGrant(app);
                var state = await grant.BeginAsync("owner", "seeded-verifier", Ct);
                var login = await grant.TakeAsync("owner", state!, Ct);
                Assert.True(await login!.CommitAsync(new BackendTokens("seeded-access", clock.GetUtcNow().AddSeconds(60),
                    "seeded-refresh-" + i, registration: registration.Registration), ["issues.read"], "test", Ct));
                provider.UserId = Guid.NewGuid().ToString();
            }
            pages.Add(await Consent(client, client));
        }

        provider.UserId = independent;
        async Task Independent()
        {
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", Ct));
            Assert.NotNull((await WireBackend.SendAsync(client, reference, discover: true))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(client, reference, Fixed))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(client, direct, Fixed))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(client, reference, "healthy__search"))["result"]);
        }

        // Lock only the affected rows. Install the unrelated grant afterwards.
        await using var transaction = await db.BeginTransactionAsync(Ct);
        if (grantLock)
            await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
        await Replace(app.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "healthy", SearchCaller()));
        await Independent();

        var initial = browserFirst ? 4 : 16;
        var lead = new Barrier(initial);
        var follow = new Barrier(20 - initial);
        var metadata = 0;
        if (!grantLock)
        {
            oauth.OnMetadata = ct => (Interlocked.Increment(ref metadata) <= initial ? lead : follow).EnterAsync(ct);
            clock.Advance(61);
        }
        var action = grantLock ? "keep" : "connect";
        Task<HttpResponseMessage>[] Browser() => pages.Take(4).Select(page => Choose(client, page, action)).ToArray();
        Task<JsonNode>[] Mcp() => Enumerable.Range(0, 16).Select(i =>
            WireBackend.SendAsync(client, users[grantLock ? i / 8 : i], Managed)).ToArray();
        Task<HttpResponseMessage>[] browser;
        Task<JsonNode>[] calls;
        try
        {
            browser = browserFirst ? Browser() : [];
            calls = browserFirst ? [] : Mcp();
            await (grantLock ? WaitForGrantLocksAsync(initial) : lead.FullAsync());
            if (browserFirst)
                calls = Mcp();
            else
                browser = Browser();
            await (grantLock ? WaitForGrantLocksAsync(20) : follow.FullAsync());

            await Task.WhenAll(pages.Skip(4).Select(page => AssertRefused(Choose(client, page, action))));
            await Independent().WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.Empty(oauth.Submitted);
            Assert.DoesNotContain(target.Calls, message => message.Host == "search.example.org");
            Assert.Equal(grantLock ? 0 : 20, metadata);
        }
        finally
        {
            lead.Release();
            follow.Release();
            await transaction.RollbackAsync(Ct);
        }

        var expected = grantLock ? HttpStatusCode.OK : HttpStatusCode.Redirect;
        foreach (var response in await Task.WhenAll(browser))
        {
            using (response)
                Assert.Equal(expected, response.StatusCode);
        }
        Assert.All(await Task.WhenAll(calls), result => Assert.NotNull(result["result"]));
        Assert.Equal(16, target.Calls.Count(message => message.Host == "search.example.org"));
        Assert.Equal(grantLock ? 0 : 16, oauth.Submitted.Count);
        Assert.Equal(oauth.Submitted.Count, oauth.Submitted.Distinct().Count());
        using var accepted = await Choose(client, pages.Last(), action);
        Assert.Equal(expected, accepted.StatusCode);
        using var replay = await Choose(client, pages.Last(), action);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        await Independent();
    }
}

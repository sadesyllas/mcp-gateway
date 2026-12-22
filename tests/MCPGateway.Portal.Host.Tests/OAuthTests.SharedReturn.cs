using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const string SharedHost = "auth.mcpgateway.test";
    private const string SharedOrigin = "https://" + SharedHost;
    private const string SharedReturn = SharedOrigin + "/signin-entra";
    private const string WestApi = "66666666-6666-4666-8666-666666666666";
    private const string WestProxy = "88888888-8888-4888-8888-888888888888";

    private void SharedLogin()
    {
        graph.Edit("defaults", f => f["callbackOrigin"] = SharedOrigin);
        graph.Edit("portals/cloudflare-mcp", p => graph.Edit("portals/west", west =>
        {
            west["backends"] = new JsonArray();
            var oauth = new JsonObject { ["scopes"] = new JsonArray("mcp.access"), ["clientSecretFile"] = "proxy_secret" };
            oauth["audience"] = WestApi;
            oauth["applicationIdUri"] = "api://" + WestApi;
            oauth["clientId"] = WestProxy;
            graph.Edit("entra/west", e => e["proxy"] = oauth);
            west["oauth"] = true;
            west["clients"] = p["clients"]!.DeepClone();
        }));
    }

    [Fact]
    public void SharedReturnRequiresExplicitCanonicalOriginAndSeparatesAuthorities()
    {
        Assert.Equal(Callback, graph.Load().Portals[Host].EntraReturn!.AbsoluteUri);
        SharedLogin();
        graph.Edit("defaults", f => f.AsObject().Remove("callbackOrigin"));
        graph.Invalid(".callbackOrigin");
        foreach (var invalid in new[] { "https://local-alias.example.org", "https://*.test", "https://auth.example.org:443",
            "http://auth.example.org", SharedOrigin + "/", SharedOrigin + "?x", SharedReturn, "https://localhost" })
        {
            graph.Edit("defaults", f => f["callbackOrigin"] = invalid);
            graph.Invalid(".callbackOrigin");
        }
        graph.Edit("defaults", f => f["callbackOrigin"] = SharedOrigin);
        foreach (var portal in graph.Load().Portals.Values.Where(p => p.OAuth != null))
            Assert.Equal(SharedReturn, portal.EntraReturn!.AbsoluteUri);

        File.Copy(Path.Combine(graph.Root, "policies/engineering.json"), Path.Combine(graph.Root, "policies/multiple.json"));
        graph.Edit("policies/multiple", f =>
        {
            f["tenants"]!.AsArray().Add(WestProxy);
        });
        graph.Edit("portals/west", f => f["policies"]![0] = "multiple");
        var graphWithTwo = graph.Load();
        Assert.Equal(SharedReturn + "/" + Tenant, graphWithTwo.Portals[Host].EntraReturn!.AbsoluteUri);
        Assert.Equal(SharedReturn + "/organizations", graphWithTwo.Portals["west.example.org"].EntraReturn!.AbsoluteUri);
    }

    [Fact]
    public async Task SharedReturnBrowserSeparatesConcurrentPortalsAcrossReplicas()
    {
        SharedLogin();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        context.SetDefaultTimeout(10000);
        var east = await context.NewPageAsync();
        var west = await context.NewPageAsync();
        var management = await context.NewPageAsync();
        async Task BeginTab(IPage page, string origin, string state)
        {
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            parameters["redirect_uri"] = WebRedirect;
            parameters["state"] = state;
            var response = await page.GotoAsync(QueryHelpers.AddQueryString(origin + "authorize", parameters));
            Assert.Equal(200, response!.Status);
            Assert.StartsWith(origin + "entra/resume?handoff=", page.Url);
            Assert.DoesNotContain("seeded-", page.Url + await page.ContentAsync());
            Assert.Equal("no-referrer", await response.HeaderValueAsync("referrer-policy"));
            Assert.Empty(await page.EvaluateAsync<string>("document.referrer"));
        }
        await Task.WhenAll(BeginTab(east, Origin, State), BeginTab(west, West, "seeded-west"),
            management.GotoAsync(West + "connections"));
        Assert.Equal(3, provider.Exchanges);
        Assert.Contains("No backends are connected", await management.ContentAsync());
        Assert.StartsWith(West + "entra/resume?", management.Url);
        foreach (var cookie in await context.CookiesAsync())
        {
            Assert.True(cookie.Secure && cookie.HttpOnly);
            Assert.StartsWith("__Host-", cookie.Name);
            Assert.Contains(cookie.Domain, new[] { Host, "west.example.org" });
        }
        async Task<string> CompleteTab(IPage page, string origin, string state)
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Finish" }).ClickAsync();
            await page.WaitForURLAsync(WebRedirect + "?*");
            var query = QueryHelpers.ParseQuery(new Uri(page.Url).Query);
            Assert.Equal(state, query["state"].ToString());
            Assert.Equal(origin, query["iss"].ToString());
            using var client = Http(right);
            client.DefaultRequestHeaders.Host = new Uri(origin).Host;
            return await Redeem(client, query["code"].ToString(), Client, WebRedirect, origin + "mcp");
        }
        var western = await CompleteTab(west, West, "seeded-west");
        var eastern = await CompleteTab(east, Origin, State);
        await List(a, eastern, HttpStatusCode.OK);
        await List(a, western, HttpStatusCode.Unauthorized);
        b.DefaultRequestHeaders.Host = "west.example.org";
        await List(b, western, HttpStatusCode.OK);
        await List(b, eastern, HttpStatusCode.Unauthorized);
        await BeginTab(east, Origin, "seeded-cancel");
        await east.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await east.WaitForURLAsync(WebRedirect + "?*");
        var refusal = QueryHelpers.ParseQuery(new Uri(east.Url).Query);
        Assert.Equal("seeded-cancel", refusal["state"].ToString());
        Assert.Equal("access_denied", refusal["error"].ToString());
        Assert.False(refusal.ContainsKey("code"));
        await management.GotoAsync(West + "connections");
        await management.GetByRole(AriaRole.Button, new() { Name = "Sign out cli" }).ClickAsync();
        await List(b, western, HttpStatusCode.Unauthorized);
        await List(a, eastern, HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> Hop(HttpClient http, string url, string cookies, int expected = 302,
        string? origin = null)
    {
        var uri = new Uri(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri.PathAndQuery);
        request.Headers.Host = uri.Authority;
        if (cookies.Length > 0)
            request.Headers.Add("Cookie", cookies);
        if (origin != null)
            request.Headers.Add("Origin", origin);
        var response = await http.SendAsync(request, Ct);
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        if (expected >= 400)
        {
            Assert.Null(response.Headers.Location);
            Assert.DoesNotContain("seeded-", await response.Content.ReadAsStringAsync(Ct));
        }
        return response;
    }

    private async Task<(string Callback, string Auth, string Portal)> SharedStart(HttpClient a, HttpClient b, string entryPath = "connections", string origin = Origin,
        string callbackOrigin = SharedOrigin)
    {
        var callback = callbackOrigin + "/signin-entra";
        using var entry = await Hop(a, origin + entryPath, "");
        var setup = entry.Headers.Location!.AbsoluteUri;
        Assert.StartsWith(callbackOrigin + "/entra/setup?handoff=", setup);
        using var start = await Hop(b, setup, "");
        var confirm = start.Headers.Location!.AbsoluteUri;
        Assert.StartsWith(origin + "entra/confirm?handoff=", confirm);
        using var replay = await Hop(a, setup, "", 400);
        using var wrong = await Hop(a, confirm, "", 400);
        using var verified = await Hop(a, confirm, Cookies(entry));
        var challenge = verified.Headers.Location!.AbsoluteUri;
        using var missing = await Hop(b, challenge, "", 400);
        using var redirect = await Hop(b, challenge, Cookies(start));
        var query = QueryHelpers.ParseQuery(redirect.Headers.Location!.Query);
        Assert.Equal(callback, query["redirect_uri"].ToString());
        Assert.Matches("^[a-zA-Z0-9_-]{43}$", query["state"].ToString());
        provider.Challenge = query["code_challenge"].ToString();
        provider.Nonce = query["nonce"].ToString();
        provider.BrowserCallback = callback;
        var code = origin == West
            ? provider.Issue(provider.Challenge, provider.Nonce, WestProxy, WestApi, callback)
            : "seeded-entra-code";
        return (callback + "?code=" + code + "&state=" + query["state"], Cookies(redirect), Cookies(entry));
    }

    [Fact]
    public async Task LocalNameCutoverAndRollbackRetireOldSessionsAndHandoffsAcrossReplicas()
    {
        const string previous = "https://atlassian-mcp.mcpkoskino.test/";
        const string oldCallback = "https://auth.mcpkoskino.test";
        SharedLogin();
        void Switch(bool legacy)
        {
            var id = legacy ? "atlassian-mcp" : "cloudflare-mcp";
            var origin = new Uri(legacy ? previous : Origin);
            var source = Path.Combine(graph.Root, "portals", legacy ? "cloudflare-mcp.json" : "atlassian-mcp.json");
            File.Move(source, Path.Combine(graph.Root, "portals", id + ".json"));
            graph.Edit("portals/" + id, p =>
            {
                p["hosts"] = new JsonArray(origin.Host);
                p["origin"] = origin.GetLeftPart(UriPartial.Authority);
            });
            graph.Edit("defaults", f => f["callbackOrigin"] = legacy ? oldCallback : SharedOrigin);
        }

        async Task<(string Token, string Cookie)> SignIn(HttpClient a, HttpClient b, string origin, string callback)
        {
            var request = Request();
            request["resource"] = origin + "mcp";
            var step = await SharedStart(a, b, QueryHelpers.AddQueryString("authorize", request), origin, callback);
            using var result = await Hop(b, step.Callback, step.Auth);
            using var page = await Hop(a, result.Headers.Location!.AbsoluteUri, step.Portal, 200);
            using var finish = await Send(b, "/finish", Cookies(page),
                new() { ["action"] = "finish", ["csrf"] = Field(await page.Content.ReadAsStringAsync(Ct)) }, origin.TrimEnd('/'));
            Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
            var query = QueryHelpers.ParseQuery(finish.Headers.Location!.Query);
            Assert.Equal(origin, query["iss"].ToString());
            var token = await Redeem(a, query["code"].ToString(), resource: origin + "mcp");
            return (token, Cookies(finish));
        }

        static HttpClient Unchanged(WebApplication host)
        {
            var http = Http(host);
            http.DefaultRequestHeaders.Host = new Uri(West).Host;
            return http;
        }

        async Task Logout(HttpClient a, HttpClient b, string session, string bearer)
        {
            var management = await SharedStart(a, b, origin: West, callbackOrigin: oldCallback);
            using var login = await Hop(b, management.Callback, management.Auth);
            using var page = await Hop(a, login.Headers.Location!.AbsoluteUri, management.Portal + "; " + session, 200);
            var html = await page.Content.ReadAsStringAsync(Ct);
            Assert.Contains("Sign out cli", html);
            using var logout = await Send(b, "/connections", Cookies(page) + "; " + session,
                new() { ["csrf"] = Field(html), ["logout"] = "yes" }, West.TrimEnd('/'));
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            Assert.Contains("Signed out", await logout.Content.ReadAsStringAsync(Ct));
            await List(a, bearer, HttpStatusCode.Unauthorized);
            await List(b, bearer, HttpStatusCode.Unauthorized);
        }

        Switch(true);
        await using var oldLeft = await StartAsync(graph, provider);
        await using var oldRight = await StartAsync(graph, provider);
        using var a = Http(oldLeft);
        using var b = Http(oldRight);
        a.DefaultRequestHeaders.Host = b.DefaultRequestHeaders.Host = new Uri(previous).Host;
        var (token, _) = await SignIn(a, b, previous, oldCallback);
        using var westBefore = Unchanged(oldLeft);
        using var westPeerBefore = Unchanged(oldRight);
        var (older, original) = await SignIn(westBefore, westPeerBefore, West, oldCallback);
        // Pre-cutover browsers have the same protected value under the previous name.
        Assert.Contains("__Host-mcpgateway.", original);
        var legacy = original.Replace("__Host-mcpgateway.", "__Host-koskino.");
        await List(b, token, HttpStatusCode.OK);
        var pending = await SharedStart(a, b, origin: previous, callbackOrigin: oldCallback);
        var keys = await Sql("""SELECT array_agg("Id" ORDER BY "Id") FROM "DataProtectionKeys" """);

        Switch(false);
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var fresh = Http(left);
        using var peer = Http(right);
        await List(fresh, token, HttpStatusCode.Unauthorized);
        using var wrong = await Hop(peer, pending.Callback, pending.Auth, 404);
        using var moved = await Hop(fresh, pending.Callback.Replace(oldCallback, SharedOrigin), pending.Auth, 400);
        Assert.Equal(2, provider.Exchanges);
        var (current, _) = await SignIn(fresh, peer, Origin, SharedOrigin);
        using var westAfter = Unchanged(left);
        using var westPeerAfter = Unchanged(right);
        await List(westAfter, older, HttpStatusCode.OK);
        var (newer, branded) = await SignIn(westAfter, westPeerAfter, West, SharedOrigin);
        Assert.Contains("__Host-mcpgateway.", branded);
        await List(peer, current, HttpStatusCode.OK);

        Switch(true);
        await using var rollback = await StartAsync(graph, provider);
        await using var rollbackPeer = await StartAsync(graph, provider);
        using var restored = Http(rollback);
        restored.DefaultRequestHeaders.Host = new Uri(previous).Host;
        await List(restored, token, HttpStatusCode.Unauthorized);
        await List(restored, current, HttpStatusCode.Unauthorized);
        using var late = await Hop(restored, pending.Callback, pending.Auth, 400);
        Assert.Equal(4, provider.Exchanges);
        using var west = Unchanged(rollback);
        using var westPeer = Unchanged(rollbackPeer);
        await List(west, older, HttpStatusCode.OK);
        await List(westPeer, newer, HttpStatusCode.OK);
        await Logout(west, westPeer, legacy, older);
        await List(west, newer, HttpStatusCode.OK);
        await Logout(westPeer, west, branded, newer);
        Assert.Equal(keys, await Sql("""SELECT array_agg("Id" ORDER BY "Id") FROM "DataProtectionKeys" """));
        var (replacement, _) = await SignIn(restored, restored, previous, oldCallback);
        await List(restored, replacement, HttpStatusCode.OK);
        await List(restored, token, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedReturnRejectsForeignBrowsersWrongRoutesAndReplaysBeforeExchange(bool omitted)
    {
        SharedLogin();
        graph.OmitProxies = omitted;
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        foreach (var endpoint in new[] { "/mcp", "/health/live", "/health/ready", "/authorize", "/connections", "/token", "/.well-known/oauth-authorization-server" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Host = SharedHost;
            using var response = await a.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        var foreign = await SharedStart(a, b);
        var valid = await SharedStart(b, a);
        var path = valid.Callback;
        using var swapped = await Hop(a, path, foreign.Auth, 400);
        using var missing = await Hop(a, path, "", 400);
        using var wrongHost = await Hop(a, path.Replace(SharedHost, Host), valid.Auth, 404);
        using var alias = await Hop(a, path.Replace(SharedHost, "local-alias.example.org"), valid.Auth, 404);
        using var wrongOrigin = await Hop(a, path, valid.Auth, 403, Origin.TrimEnd('/'));
        foreach (var invalid in new[] { path.Replace("/signin-entra", "/signin-entra/"), path + "&returnUrl=" + West,
            path + "&iss=" + West, path + "&state=seeded-wrong", path + "&error=denied", path + "&error_uri=" + West })
            using (await Hop(b, invalid, valid.Auth, 400)) { }
        await Sql("""ALTER TABLE "Interactions" RENAME TO unavailable""");
        using var unavailable = await Hop(a, path, valid.Auth, 503);
        await Sql("""ALTER TABLE unavailable RENAME TO "Interactions" """);
        var denied = foreign.Callback.Replace("code=seeded-entra-code", "error=access_denied&error_description=seeded-provider");
        using var refusal = await Hop(a, denied, foreign.Auth, 400);
        using var refused = await Hop(b, foreign.Callback, foreign.Auth, 400);
        Assert.Equal(0, provider.Exchanges);

        var gate = left.Services.GetRequiredService<Admission>();
        var definition = left.Services.GetRequiredService<PortalConfiguration>().Portals[Host];
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slots = Enumerable.Range(0, 16).Select(_ =>
        {
            var http = new DefaultHttpContext();
            http.Features.Set(definition);
            http.Request.Path = "/authorize";
            return gate.AdmitAsync(http, _ => release.Task);
        }).ToArray();
        try
        {
            using var busy = await Hop(a, path, valid.Auth, 429);
            Assert.Equal(0, provider.Exchanges);
        }
        finally
        {
            release.SetResult();
            await Task.WhenAll(slots);
        }
        using var success = await Hop(a, path, valid.Auth);
        var receipt = success.Headers.Location!.AbsoluteUri;
        var persisted = (string)(await Sql("""SELECT string_agg(row_to_json(i)::text, '') FROM "Interactions" i"""))!;
        foreach (var marker in new[] { provider.UserId, provider.AccessToken!, provider.Nonce!, receipt.Split('=')[1] })
            Assert.DoesNotContain(marker, persisted);
        Assert.Matches("^https://cloudflare-mcp[.]mcpgateway[.]test/entra/resume[?]handoff=[a-zA-Z0-9_-]{43}$", receipt);
        using var replay = await Hop(b, path, valid.Auth, 400);
        Assert.Equal(1, provider.Exchanges);
        using var otherPortal = await Hop(b, receipt.Replace(Origin, West), valid.Portal, 400);
        using var wrongTab = await Hop(b, receipt, foreign.Portal, 400);
        using var good = await Hop(b, receipt, valid.Portal, 200);
        using var spent = await Hop(a, receipt, valid.Portal, 400);
    }

    [Fact]
    public async Task SharedReturnDetachRetiresLiveStateBeforeDirectOnlyStartup()
    {
        var token = await Redeem(first, await Code());
        await one.StopAsync(Ct);
        await two.StopAsync(Ct);
        SharedLogin();
        foreach (var portal in graph.Load().Portals.Values.DistinctBy(p => p.Id))
            graph.Edit("portals/" + portal.Id, p => p["backends"] = new JsonArray());
        (string Callback, string Auth, string Portal) old;
        string receipt;
        string cookie;
        await using (var original = await StartAsync(graph, provider))
        {
            using var client = Http(original);
            var exchanged = await SharedStart(client, client);
            using var result = await Hop(client, exchanged.Callback, exchanged.Auth);
            receipt = result.Headers.Location!.AbsoluteUri;
            cookie = exchanged.Portal;
            old = await SharedStart(client, client);
        }

        // Even a drained, empty graph still has live portal revisions.
        await using (var drained = await StartAsync(graph, provider))
        {
            using var client = Http(drained);
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", Ct));
        }
        var registrations = new Dictionary<string, JsonNode>();
        foreach (var id in new[] { "cloudflare-mcp", "west" })
            graph.Edit("portals/" + id, portal =>
            {
                registrations[id] = portal["clients"]!.DeepClone();
                portal.AsObject().Remove("clients");
                portal.AsObject().Remove("oauth");
            });
        await PublishAsync(graph);
        Assert.All((await PublishAsync(graph)).Values, count => Assert.Equal(0L, count));
        var mount = Path.Combine(graph.Secrets, "oauth_database");
        File.Move(mount, mount + ".offline");
        await using (var direct = await StartAsync(graph, provider))
        {
            using var client = Http(direct);
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", Ct));
            using var disabled = await client.GetAsync("/connections", Ct);
            Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        }
        File.Move(mount + ".offline", mount);
        foreach (var (id, registration) in registrations)
            graph.Edit("portals/" + id, portal => { portal["oauth"] = true; portal["clients"] = registration; });
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "Interactions" WHERE "ExpiresAt" > clock_timestamp()"""));
        var count = provider.Exchanges;
        using var stale = await Hop(a, old.Callback, old.Auth, 400);
        using var late = await Hop(b, receipt, cookie, 400);
        Assert.Equal(count, provider.Exchanges);
        await List(a, token, HttpStatusCode.Unauthorized);
        var fresh = await SharedStart(b, a);
        using var valid = await Hop(b, fresh.Callback, fresh.Auth);
        using var page = await Hop(a, valid.Headers.Location!.AbsoluteUri, fresh.Portal, 200);
        Assert.Contains("No backends are connected", await page.Content.ReadAsStringAsync(Ct));
        Assert.Equal(count + 1, provider.Exchanges);
    }

    [Fact]
    public async Task SharedReturnFailsClosedOnExpiryLogoutAndStaleConfiguration()
    {
        using var issued = await Finish(await Wizard());
        SharedLogin();
        await using var left = await StartAsync(graph, provider);
        using var a = Http(left);
        var stale = await SharedStart(a, a);
        var valid = await SharedStart(a, a);
        using var receipt = await Hop(a, valid.Callback, valid.Auth);
        var resume = receipt.Headers.Location!.AbsoluteUri;
        var management = await SharedStart(a, a);
        using var login = await Hop(a, management.Callback, management.Auth);
        using var page = await Hop(a, login.Headers.Location!.AbsoluteUri, management.Portal + "; " + Cookies(issued), 200);
        using var logout = await Send(a, "/connections", Cookies(page) + "; " + Cookies(issued),
            new() { ["csrf"] = Field(await page.Content.ReadAsStringAsync(Ct)), ["logout"] = "yes" });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        using var late = await Hop(a, resume, valid.Portal, 400);
        var expired = await SharedStart(a, a);
        using var success = await Hop(a, expired.Callback, expired.Auth);
        await Sql("""UPDATE "Interactions" SET "ExpiresAt" = now() WHERE "ExpiresAt" < now() + interval '61 seconds' """);
        using var tooLate = await Hop(a, success.Headers.Location!.AbsoluteUri, expired.Portal, 400);
        graph.Edit("entra/local", p => p["proxy"]!["scopes"] = new JsonArray("mcp.access", "extra"));
        await using var changed = await StartAsync(graph, provider);
        using var b = Http(changed);
        var count = provider.Exchanges;
        using var invalidated = await Hop(b, stale.Callback, stale.Auth, 400);
        Assert.Equal(count, provider.Exchanges);
    }
}

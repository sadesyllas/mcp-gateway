using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Backends;
using MCPGateway.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using OpenIddict.Server;
using OpenIddict.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const string SharedBackend = SharedOrigin + "/signin-backend";

    private void SharedBackends()
    {
        BackendGraph();
        SharedLogin();
        graph.Edit("portals/west", p => p["backends"] = ExampleGraph.Mappings("search"));
    }

    private async Task<(string Challenge, string Auth, string Portal)> SharedBackendChallenge(HttpClient a, HttpClient b)
    {
        var entry = await SharedStart(a, b, QueryHelpers.AddQueryString("authorize", Request()));
        using var receipt = await Hop(a, entry.Callback, entry.Auth);
        using var page = await Hop(b, receipt.Headers.Location!.AbsoluteUri, entry.Portal, 200);
        var cookies = Cookies(page);
        using var connect = await Choose(a, (cookies, Field(await page.Content.ReadAsStringAsync(Ct))), "connect");
        var setup = connect.Headers.Location!.AbsoluteUri;
        Assert.StartsWith(SharedOrigin + "/backend/setup?handoff=", setup);
        using var start = await Hop(b, setup, "");
        using var replay = await Hop(a, setup, "", 400);
        var confirm = start.Headers.Location!.AbsoluteUri;
        Assert.StartsWith(Origin + "backend/confirm?handoff=", confirm);
        using var foreign = await Hop(a, confirm, "", 400);
        var portal = cookies + "; " + Cookies(connect);
        using var verified = await Hop(b, confirm, portal);
        var challenge = verified.Headers.Location!.AbsoluteUri;
        Assert.StartsWith(SharedOrigin + "/backend/challenge?handoff=", challenge);
        using var missing = await Hop(a, challenge, "", 400);
        return (challenge, Cookies(start), portal);
    }

    private async Task<(string Callback, string Auth, string Portal)> BackendStart(HttpClient a, HttpClient b, IndependentProvider oauth)
    {
        var step = await SharedBackendChallenge(a, b);
        using var authorization = await Hop(b, step.Challenge, step.Auth);
        return (oauth.Accept(authorization.Headers.Location!), step.Auth, step.Portal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedBackendValidatesIssuerAndPathOnSuccessAndDenial(bool advertised)
    {
        SharedBackends();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend, OmitIssuerSupport = !advertised };
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        var exchanges = 0;
        foreach (var denied in new[] { true, false })
        {
            foreach (var variant in new[] { "wrong", "duplicate", "absent", "path", "extra", "valid" })
            {
                var tab = await BackendStart(a, b, oauth);
                var url = denied ? tab.Callback.Replace("code=seeded-independent-code", "error=denied&error_description=seeded-error") : tab.Callback;
                url = variant switch
                {
                    "absent" => url.Split("&iss")[0],
                    "wrong" => url.Split("&iss")[0] + "&iss=" + Uri.EscapeDataString(BackendIssuer + "/"),
                    "duplicate" => url + "&iss=" + Uri.EscapeDataString(BackendIssuer),
                    "path" => url.Replace(oauth.CallbackUri, advertised ? SharedBackend + "/other" : SharedBackend),
                    "extra" => url + "&returnUrl=" + West,
                    _ => url
                };
                var valid = variant == "valid" || !advertised && variant == "absent";
                using var callback = await Hop(b, url, tab.Auth, valid ? 302 : 400);
                using var replay = await Hop(a, tab.Callback, tab.Auth, 400);
                Assert.Equal(exchanges, oauth.Exchanges);
                if (valid)
                {
                    var next = callback.Headers.Location!.AbsoluteUri;
                    Assert.Matches("^https://cloudflare-mcp[.]mcpgateway[.]test/backend/resume[?]handoff=[a-zA-Z0-9_-]{43}$", next);
                    using var resume = await Hop(a, next, tab.Portal);
                    using var page = await Receipt(b, resume, tab.Portal);
                    var html = await page.Content.ReadAsStringAsync(Ct);
                    Assert.Contains(denied ? "declined" : "Connected.", html);
                    Assert.DoesNotContain("seeded-", html);
                    if (!denied)
                        exchanges++;
                }
                Assert.Equal(exchanges, oauth.Exchanges);
                Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
                Assert.Equal(1, oauth.Registrations);
            }
        }
    }

    [Fact]
    public async Task SharedBackendRequiresBothBrowsersAndRejectsCrossFlowReplayOutageAndExpiry()
    {
        SharedBackends();
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend };
        var markers = new List<string> { "seeded-" };
        await using (var left = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        await using (var right = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            oauth.Attach(left);
            oauth.Attach(right);
            using var a = Http(left);
            using var b = Http(right);
            var other = await BackendStart(a, b, oauth);
            var tab = await BackendStart(b, a, oauth);
            var entra = await SharedStart(a, b);
            using var cross = await Hop(a, entra.Callback.Replace(SharedReturn, SharedBackend), entra.Auth, 400);
            using var wrong = await Hop(a, tab.Callback.Replace(SharedBackend, SharedReturn), tab.Auth, 400);
            using var swapped = await Hop(a, tab.Callback, other.Auth, 400);
            using var missing = await Hop(a, tab.Callback, "", 400);
            using var wrongHost = await Hop(a, tab.Callback.Replace(SharedHost, Host), tab.Auth, 404);
            using var alias = await Hop(b, tab.Callback.Replace(SharedHost, "local-alias.example.org"), tab.Auth, 404);
            using var origin = await Hop(b, tab.Callback, tab.Auth, 403, West.TrimEnd('/'));
            await Sql("""ALTER TABLE "Interactions" RENAME TO unavailable""");
            using var unavailable = await Hop(a, tab.Callback, tab.Auth, 503);
            await Sql("""ALTER TABLE unavailable RENAME TO "Interactions" """);
            using var callback = await Hop(a, tab.Callback, tab.Auth);
            var resume = callback.Headers.Location!.AbsoluteUri;
            markers.Add(QueryHelpers.ParseQuery(new Uri(tab.Callback).Query)["state"].ToString());
            markers.Add(resume.Split('=')[1]);
            var payload = (string)(await Sql("""SELECT string_agg(row_to_json(i)::text, '') FROM "Interactions" i"""))!;
            Assert.All(markers, marker => Assert.DoesNotContain(marker, payload));
            using var foreign = await Hop(a, resume, other.Portal, 400);
            using var misplaced = await Hop(b, resume.Replace(Origin, West), tab.Portal, 400);
            using var unbound = await Hop(a, resume, "", 400);
            Assert.Equal(0, oauth.Exchanges);
            using var result = await Hop(b, resume, tab.Portal);
            using var replay = await Hop(a, resume, tab.Portal, 400);
            using var finish = await Receipt(a, result, tab.Portal);
            Assert.Equal(1, oauth.Exchanges);
            var stale = await BackendStart(a, b, oauth);
            var late = await BackendStart(b, a, oauth);
            using var pending = await Hop(a, late.Callback, late.Auth);
            await Sql("""UPDATE "Interactions" SET "ExpiresAt" = now() WHERE "ExpiresAt" < now() + interval '61 seconds' """);
            using var expired = await Hop(a, pending.Headers.Location!.AbsoluteUri, late.Portal, 400);
            graph.Edit("backends/search", backend => backend["auth"]!["scopes"] = new JsonArray("changed"));
            await using var changed = await StartAsync(graph, provider);
            using var c = Http(changed);
            using var invalidated = await Hop(c, stale.Callback, stale.Auth, 400);
            Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.registrations"));
            Assert.Null(await SearchGrant(changed).ReadAsync(Ct));
            Assert.Equal(1, oauth.Exchanges);
        }
        Assert.Contains("BackendOAuth", receiver.Raw);
        Assert.All(markers, marker => Assert.DoesNotContain(marker, receiver.Raw));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SharedBackendBrowserReusesRegistrationAcrossPortalsAndKeepsGrantsSeparate(bool advertised, bool configured)
    {
        // The shared browser fixture deliberately does not capture tokens from
        // concurrent tabs. Obtain a delegated token separately for direct listing.
        if (configured && advertised)
            await Connections();
        SharedBackends();
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"name":"search","connection":"west"}]"""));
        if (configured)
            graph.Edit("backends/search", backend =>
            {
                backend["auth"]!["registration"] = "preRegistered";
                backend["auth"]!["clientId"] = "controlled-client";
            });
        using var oauth = new IndependentProvider
        {
            ExpectedCallback = SharedBackend,
            OmitIssuerSupport = !advertised,
            Lifetime = 30,
            Refresh = _ => Task.FromResult(Refreshed()),
            Revocation = RevokeEndpoint,
            Revoke = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
        };
        var clock = new RefreshClock();
        await using var left = await StartAsync(graph, provider, time: clock);
        await using var right = await StartAsync(graph, provider, time: clock);
        await using var target = new WireBackend();
        await target.StartAsync();
        foreach (var app in new[] { left, right })
        {
            oauth.Attach(app);
            target.Attach(app);
        }
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        context.SetDefaultTimeout(10000);
        var east = await context.NewPageAsync();
        var west = await context.NewPageAsync();
        async Task BeginTab(IPage page, string origin, string state)
        {
            var parameters = Request();
            parameters["resource"] = origin + "mcp";
            parameters["redirect_uri"] = WebRedirect;
            parameters["state"] = state;
            await page.GotoAsync(QueryHelpers.AddQueryString(origin + "authorize", parameters));
            await page.Locator("button[value=connect]").WaitForAsync();
        }
        await Task.WhenAll(BeginTab(east, Origin, State), BeginTab(west, West, "seeded-west"));
        async Task ConnectTab(IPage page, string origin, string marker)
        {
            oauth.Access = marker;
            await page.Locator("button[value=connect]").ClickAsync();
            await page.WaitForURLAsync(origin + "connections/complete/*");
            Assert.Empty(await page.EvaluateAsync<string>("document.referrer"));
            Assert.DoesNotContain("seeded-", await page.ContentAsync());
        }
        await ConnectTab(east, Origin, "seeded-east");
        await ConnectTab(west, West, "seeded-west");
        Assert.Equal(configured ? 0 : 1, oauth.Registrations);
        Assert.Equal(2, oauth.Exchanges);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        Assert.DoesNotContain(await context.CookiesAsync(), cookie => cookie.Domain == SharedHost || cookie.Domain.StartsWith('.'));
        async Task<string> FinishTab(IPage page, string origin, string state)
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
        var western = await FinishTab(west, West, "seeded-west");
        var eastern = await FinishTab(east, Origin, State);
        using var westernClient = Http(left);
        westernClient.DefaultRequestHeaders.Host = "west.example.org";
        Assert.NotNull((await Call(westernClient, western, name: "west_find__search"))["result"]);
        Assert.Equal("Bearer seeded-west", target.Calls.Last().Headers["Authorization"]);
        Assert.NotNull((await Call(b, eastern))["result"]);
        Assert.Equal("Bearer seeded-east", target.Calls.Last().Headers["Authorization"]);
        clock.Advance(31);
        oauth.Revocation = "";
        var outage = await WireBackend.SendAsync(b, eastern);
        Assert.Contains("temporarily unavailable", (string?)outage["error"]!["message"]);
        Assert.Empty(oauth.Submitted);
        oauth.Revocation = RevokeEndpoint;
        Assert.NotNull((await Call(a, eastern))["result"]);
        Assert.Equal(FirstRefresh, Assert.Single(oauth.Submitted));
        Assert.NotNull((await Call(westernClient, western, name: "west_find__search"))["result"]);
        Assert.Equal([FirstRefresh, FirstRefresh], oauth.Submitted.ToArray());
        await east.GotoAsync(Origin + "connections");
        await (await ConfirmDisconnect(east, "search/default")).ClickAsync();
        await east.GetByText("accepted revocation", new() { Exact = false }).WaitForAsync();
        if (configured && advertised)
        {
            await DashboardResult(east, "32-accepted", "search/default", "Provider accepted revocation");
            await List(a, provider.AccessToken!, HttpStatusCode.OK);
            await ReopenConnections(east);
            await east.GetByRole(AriaRole.Radio, new() { Name = Proxy }).CheckAsync();
            await east.GetByRole(AriaRole.Button, new() { Name = "Review access" }).ClickAsync();
            await east.Locator("button[value=skip]").ClickAsync();
            await east.GetByRole(AriaRole.Link, new() { Name = "Manage connections" }).ClickAsync();
            Assert.StartsWith(Origin + "entra/resume", east.Url);
            Assert.Equal(0, await east.GetByRole(AriaRole.Radio).CountAsync());
            await List(b, provider.AccessToken!, HttpStatusCode.OK);
            await ReopenConnections(east);
        }
        Assert.Equal(Rotated, Assert.Single(oauth.Revoked));
        Assert.Equal(configured ? 0 : 1, oauth.Registrations);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://foreign.example.org/revoke")]
    [InlineData("https://login.example.org/revoke?seeded-query")]
    public async Task SharedBackendInvalidRevocationMetadataPreservesRegistrationAndApproval(string invalid)
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        await pair.StartAsync();
        pair.Provider.Revocation = invalid;
        using var rejected = await Choose(pair.A, await Consent(pair.B, pair.A), "connect");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Null(rejected.Headers.Location);
        var html = await rejected.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Provider unavailable. No permissions changed.", html);
        Assert.DoesNotContain("seeded-", html);

        pair.Clock.Advance(61);
        var failed = await WireBackend.SendAsync(pair.B, pair.Reference);
        Assert.Contains("temporarily unavailable", (string?)failed["error"]!["message"]);
        Assert.Empty(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
        Assert.Equal(1, pair.Provider.Registrations);
        var retained = (await SearchGrant(pair.Left).ReadAsync(Ct))!;
        Assert.True(retained.Approved);
        Assert.False(retained.RefreshPending);
        Assert.Equal(pair.Original.Version, retained.Version);
        Assert.Equal(pair.Original.Registration, retained.Registration);
        Assert.Equal(FirstRefresh, retained.Refresh(pair.Now));

        pair.Provider.Revocation = RevokeEndpoint;
        Assert.NotNull((await Call(pair.A, pair.Reference))["result"]);
        Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
        Assert.Equal(pair.Original.Registration, (await pair.Grant.ReadAsync(Ct))!.Registration);
        Assert.Equal(1, pair.Provider.Registrations);

        pair.Provider.Revocation = RevokeEndpoint + "/new";
        pair.Clock.Advance(61);
        AssertReconnect(await Call(pair.B, pair.Reference));
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        Assert.Single(pair.Provider.Submitted);
    }

    [Fact]
    public async Task SharedBackendRegistrationLossOrReplacementNeverAuthorizesOldWork()
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        pair.Provider.Revoke = _ => throw new InvalidOperationException();
        await pair.StartAsync();
        var pending = await Connect(pair.A, pair.B, pair.Provider);
        var original = pair.Original.Registration!;
        await Sql("DELETE FROM backend_auth.registrations");
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        Assert.False((await pair.Grant.InspectAsync(Ct))!.LoginPending);
        var fresh = await Connect(pair.B, pair.A, pair.Provider);
        using var rejected = await Send(pair.A, pending.Path, pending.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(1, pair.Provider.Exchanges);
        using var accepted = await Send(pair.B, fresh.Path, fresh.Cookies);
        using var receipt = await Receipt(pair.A, accepted, fresh.Cookies);
        var current = (await pair.Grant.ReadAsync(Ct))!.Registration!;
        Assert.Equal(original.ClientId, current.ClientId);
        Assert.NotEqual(original.Generation, current.Generation);
        var portal = graph.Load().Portals[Host];
        var backend = portal.Backends.Single();
        Assert.False(await pair.Left.Services.GetRequiredService<BackendOAuth>().RevokeAsync(portal, backend,
            new BackendTokens("seeded-old", pair.Now.AddMinutes(1), registration: original)));
        Assert.Empty(pair.Provider.Revoked);
        pair.Provider.OmitIssuerSupport = true;
        pair.Clock.Advance(61);
        AssertReconnect(await Call(pair.B, pair.Reference));
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        Assert.Equal(2, pair.Provider.Registrations);
        Assert.Empty(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
    }

    [Fact]
    public async Task SharedBackendFencesConcurrentAndLostRegistrationsAndDistinctIds()
    {
        BackendGraph();
        File.Copy(Path.Combine(graph.Root, "backends/search.json"), Path.Combine(graph.Root, "backends/other.json"));
        graph.Edit("backends/other", b =>
        {
            b["code"] = "other";
        });
        graph.Edit("portals/cloudflare-mcp", p => p["backends"]!.AsArray().Add(new JsonObject { ["name"] = "other" }));
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider();
        oauth.Attach(left);
        oauth.Attach(right);
        var portal = graph.Load().Portals[Host];
        var a = left.Services.GetRequiredService<BackendOAuth>();
        var b = right.Services.GetRequiredService<BackendOAuth>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oauth.OnRegistration = async ct =>
        {
            waiting.SetResult();
            await release.Task.WaitAsync(ct);
            throw new HttpRequestException("seeded-lost");
        };
        var firstAttempt = a.DiscoverAsync(portal, portal.Backends[0], Ct);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        await Assert.ThrowsAsync<GrantStoreException>(() => b.DiscoverAsync(portal, portal.Backends[0], Ct));
        release.SetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => firstAttempt);
        await Assert.ThrowsAsync<GrantStoreException>(() => b.DiscoverAsync(portal, portal.Backends[0], Ct));
        Assert.Equal(1, oauth.Registrations);
        await Sql("""UPDATE backend_auth.registrations SET "Started" = now() - interval '65 seconds' """);
        oauth.OnRegistration = null;
        var shared = await b.DiscoverAsync(portal, portal.Backends[0], Ct);
        Assert.Equal(shared, await a.DiscoverAsync(portal, portal.Backends[0], Ct));
        oauth.Registered = "seeded-other-client";
        var other = await a.DiscoverAsync(portal, portal.Backends[1], Ct);
        Assert.NotEqual(other.Registration, shared.Registration);
        Assert.Equal("seeded-other-client", other.Registration.ClientId);
        Assert.Equal(shared.Redirect, other.Redirect);
        Assert.Equal(3, oauth.Registrations);
        var storage = right.Services.GetRequiredService<IBackendRegistrationStore>();
        var generation = shared.Registration;
        var replacement = await storage.GetOrRegisterAsync(generation.Key, "new-metadata", generation.Generation,
            _ => Task.FromResult("seeded-next"), Ct);
        await Assert.ThrowsAsync<GrantStoreException>(() => storage.GetOrRegisterAsync(generation.Key,
            generation.Binding, generation.Generation, _ => throw new InvalidOperationException(), Ct));
        Assert.Equal(replacement, await storage.ReadAsync(generation.Key, Ct));
        Assert.True(await b.IsCurrentAsync(other, Ct));
        Assert.False(await b.IsCurrentAsync(shared, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedBackendUpgradeRetiresLegacyRecordsOnceAndPreservesPortalSession(bool beforeRegistrationBinding)
    {
        var code = await Code();
        // Pre-cutover references had a random unprefixed subject.
        one.Services.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue.Handlers.Insert(0,
            OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ProcessSignInContext>()
                .UseInlineHandler(context =>
                {
                    context.Principal!.SetClaim(OpenIddictConstants.Claims.Subject, Guid.NewGuid().ToString("N"));
                    return ValueTask.CompletedTask;
                }).SetOrder(int.MinValue).Build());
        var reference = await Redeem(first, code);
        Assert.Equal(32, await Sql("""SELECT length("Subject") FROM "OpenIddictTokens" WHERE "Status" = 'valid' """));
        BackendGraph();
        (string Path, string Cookies) callback;
        (string Cookies, string Csrf) choice;
        using var oauth = new IndependentProvider();
        await using (var old = await StartAsync(graph, provider))
        {
            using var browser = Http(old);
            oauth.Attach(old);
            var grant = SearchGrant(old);
            var initial = await Connect(browser, browser, oauth);
            using var connected = await Send(browser, initial.Path, initial.Cookies);
            Assert.Equal(HttpStatusCode.Redirect, connected.StatusCode);
            var current = (await grant.ReadAsync(Ct))!;
            Assert.NotNull(await grant.TryLeaseAsync(current.Version, TimeSpan.FromSeconds(30), Ct));
            callback = await Connect(browser, browser, oauth);
            choice = await Consent(browser, browser);
            Assert.Equal(1, oauth.Registrations);
            Assert.Equal(1L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        }
        await RevertRetentionSchemaAsync();
        // Recreate a populated pre-cutover database without attempting a destructive downgrade.
        await Sql("""
            ALTER TABLE backend_auth.named_grants RENAME TO grants;
            ALTER TABLE backend_auth.grants RENAME CONSTRAINT "PK_named_grants" TO "PK_grants";
            ALTER INDEX backend_auth."IX_named_grants_ExpiresAt" RENAME TO "IX_grants_ExpiresAt";
            ALTER TABLE backend_auth.named_mappings RENAME TO mappings;
            ALTER TABLE backend_auth.mappings RENAME CONSTRAINT "PK_named_mappings" TO "PK_mappings";
            DELETE FROM backend_auth."__EFMigrationsHistory" WHERE "MigrationId" = '20261220084651_NamedConnections';
            """);
        if (beforeRegistrationBinding)
            await Sql("""DELETE FROM backend_auth."__EFMigrationsHistory" WHERE "MigrationId" = '20261220010000_RegistrationBinding'""");
        await using var upgraded = await StartAsync(graph, provider);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        Assert.Equal(beforeRegistrationBinding ? 0L : 1L, await Sql("SELECT count(*) FROM backend_auth.registrations"));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        using var client = Http(upgraded);
        oauth.Attach(upgraded);
        await List(client, reference, HttpStatusCode.OK);
        using var expired = await Send(client, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        using var obsolete = await Choose(client, choice, "connect");
        Assert.Equal(HttpStatusCode.BadRequest, obsolete.StatusCode);
        Assert.Equal(1, oauth.Exchanges);
        var fresh = await Connect(client, client, oauth);
        using var accepted = await Send(client, fresh.Path, fresh.Cookies);
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal(beforeRegistrationBinding ? 2 : 1, oauth.Registrations);
        Assert.Equal(2, oauth.Exchanges);
        await using var restarted = await StartAsync(graph, provider);
        Assert.NotNull(await SearchGrant(restarted).ReadAsync(Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedBackendCancellationFencesCallbackAndResumeAcrossReplicas(bool logout)
    {
        using var issued = await Finish(await Wizard());
        SharedBackends();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend };
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        var firstTab = await BackendStart(a, b, oauth);
        var secondTab = await BackendStart(b, a, oauth);
        using var accepted = await Hop(b, firstTab.Callback, firstTab.Auth);
        var management = await SharedStart(a, b);
        using var receipt = await Hop(a, management.Callback, management.Auth);
        using var page = await Hop(b, receipt.Headers.Location!.AbsoluteUri, management.Portal + "; " + Cookies(issued), 200);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Contains("pending", html);
        var cookies = Cookies(issued) + "; " + Cookies(page);
        using var cancelled = logout
            ? await Send(a, "/connections", cookies, new() { ["csrf"] = Field(html), ["logout"] = "yes" })
            : await Choose(b, (cookies, Field(html.Split(BackendForm).Last())), "disconnect");
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        using var resume = await Hop(a, accepted.Headers.Location!.AbsoluteUri, firstTab.Portal, 400);
        using var callback = await Hop(b, secondTab.Callback, secondTab.Auth, 400);
        Assert.Null(await SearchGrant(right).ReadAsync(Ct));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.Equal(0, oauth.Exchanges);
    }
}

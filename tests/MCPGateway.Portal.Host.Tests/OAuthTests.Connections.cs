using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private async Task<(string Html, string Cookie, string Csrf)> Connections(string session = "")
    {
        var callback = await Begin(first, provider, null);
        using var response = await Send(second, callback.Path, callback.Cookies + "; " + session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("MCPGateway connections", html);
        Assert.Contains("No backends are connected", html);
        Assert.DoesNotContain("seeded-", html);
        Assert.DoesNotContain(provider.AccessToken!, html);
        Assert.True(response.Headers.CacheControl!.NoStore);
        return (html, Cookies(response) + "; " + session,
            Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value);
    }

    private async Task AssertCallbackUnavailable(HttpClient target, (string Path, string Cookies) callback)
    {
        var exchanges = provider.Exchanges;
        using var failed = await Send(target, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.True(failed.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", Assert.Single(failed.Headers.GetValues("Referrer-Policy")));
        Assert.Null(failed.Headers.Location);
        Assert.Empty(failed.Headers.WwwAuthenticate);
        Assert.Empty(await failed.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(exchanges, provider.Exchanges);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectionsCallbackReturns503DuringDatabaseLossAndRecovers(bool warm, bool reverse)
    {
        if (warm)
            await Connections();
        var (source, target) = reverse ? (second, first) : (first, second);
        var callback = await Begin(source, provider, null);
        await DisableDatabaseAsync();
        await AssertCallbackUnavailable(target, callback);
        await database.AllowConnectionsAsync(db.Database, true, Ct);
        var fresh = await Begin(source, provider, null);
        using var recovered = await Send(target, fresh.Path, fresh.Cookies);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Contains("No backends are connected", await recovered.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task ConnectionsCallbackDuringInteractionStoreOutageReturnsTemporaryFailureAndRecovers()
    {
        var callback = await Begin(first, provider, null);
        await Sql("""ALTER TABLE "Interactions" RENAME TO unavailable""");
        await AssertCallbackUnavailable(second, callback);
        await Sql("""ALTER TABLE unavailable RENAME TO "Interactions" """);
        await Connections();
        Assert.Equal(1, provider.Exchanges);
    }

    [Fact]
    public async Task ConnectionsCallbackNeedsSharedKeysOnFirstUse()
    {
        // The first host starts on an empty database. Let the second host issue state
        // before the first has read the newly provisioned Data Protection keys.
        var callback = await Begin(second, provider, null);
        await Sql("""ALTER TABLE "DataProtectionKeys" RENAME TO unavailable""");
        await AssertCallbackUnavailable(first, callback);
        await Sql("""ALTER TABLE unavailable RENAME TO "DataProtectionKeys" """);
        await Connections();
        Assert.Equal(1, provider.Exchanges);
    }

    [Fact]
    public async Task InvalidExpiredAndReplayedConnectionsCallbacksRemainClientErrors()
    {
        var expired = await Begin(first, provider, null);
        using var malformed = await Send(second, expired.Path + "invalid", expired.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        await Sql("""UPDATE "Interactions" SET "ExpiresAt"=now()-interval '1 minute' """);
        using var late = await Send(second, expired.Path, expired.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        var valid = await Begin(first, provider, null);
        using var accepted = await Send(second, valid.Path, valid.Cookies);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var replayed = await Send(first, valid.Path, valid.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
        Assert.Equal(1, provider.Exchanges);
    }

    private async Task<string> WorkloadAsync()
    {
        using var tenant = new HttpClient(provider, disposeHandler: false);
        using var grant = await tenant.PostAsync(Authority + "/oauth2/v2.0/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = Proxy,
                ["client_secret"] = "seeded-workload-secret",
                ["grant_type"] = "client_credentials",
                ["scope"] = ApplicationIdUri + "/.default"
            }), Ct);
        return JsonNode.Parse(await grant.Content.ReadAsStringAsync(Ct))!["access_token"]!.ToString();
    }

    [Fact]
    public async Task HeadlessClientCredentialsReceiveNoBrowserHandoffOrInteractiveAccess()
    {
        var token = await WorkloadAsync();
        await Both(token, HttpStatusCode.OK);
        using var discovery = await Protocol(first, token, "server/discover");
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        Assert.DoesNotContain("connections", await discovery.Content.ReadAsStringAsync(Ct));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connections");
        request.Headers.Add("Authorization", "Bearer " + token);
        using var denied = await second.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Null(denied.Headers.Location);
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "Interactions" """));
        Assert.Equal(0, provider.Exchanges);
    }

    private async Task<(string Html, string Cookie, string Csrf)> ApplicationDashboard(HttpClient left, HttpClient right)
    {
        var (cookies, html) = await ManageAsync(left, right);
        return (html, cookies, Field(html));
    }

    [Fact]
    public async Task DirectListingCreatesOneProtectedRequestOnlyTheSameUserCanConfirm()
    {
        _ = await Code();
        BackendGraph();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        using var first = Http(a);
        using var second = Http(b);
        Task<(string Html, string Cookie, string Csrf)> Dashboard() => ApplicationDashboard(first, second);
        var user = provider.UserId;
        await List(first, provider.AccessToken!, HttpStatusCode.OK);
        await List(second, provider.AccessToken!, HttpStatusCode.OK);
        var payload = (string)(await Sql("""SELECT "Payload" FROM "Interactions" """))!;
        foreach (var secret in new[] { user, Proxy, provider.AccessToken! })
            Assert.DoesNotContain(secret, payload);
        provider.UserId = Guid.NewGuid().ToString();
        var other = await Dashboard();
        Assert.DoesNotContain(Proxy, other.Html);
        Assert.DoesNotContain("Review access", other.Html);
        provider.UserId = user;
        var page = await Dashboard();
        Assert.Contains(Proxy, page.Html);
        var handle = Regex.Match(page.Html, "name=\"client\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(handle);
        var selection = new Dictionary<string, string> { ["csrf"] = page.Csrf, ["client"] = handle };
        using var missing = await Send(first, "/connections", "", selection);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var forged = await Send(first, "/connections", page.Cookie, new() { ["csrf"] = page.Csrf, ["client"] = Proxy });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var parallel = await Dashboard();
        using var confirmed = await Send(first, "/connections", page.Cookie, selection);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Contains("Allow and connect", await confirmed.Content.ReadAsStringAsync(Ct));
        using var replay = await Send(second, "/connections", page.Cookie, selection);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.DoesNotContain("Review access", (await Dashboard()).Html);
        await List(first, provider.AccessToken!, HttpStatusCode.OK);
        selection["csrf"] = parallel.Csrf;
        using var stale = await Send(second, "/connections", parallel.Cookie, selection);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
    }

    [Fact]
    public async Task DirectRequestExpiresByEntraExpiryAndCannotBeConfirmedLate()
    {
        provider.Lifetime = 60;
        _ = await Code();
        BackendGraph();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        using var first = Http(a);
        using var second = Http(b);
        Task<(string Html, string Cookie, string Csrf)> Dashboard() => ApplicationDashboard(first, second);
        var direct = provider.AccessToken!;
        await List(first, direct, HttpStatusCode.OK);
        var end = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(direct).ValidTo;
        Assert.True((DateTime)(await Sql("""SELECT "ExpiresAt" FROM "Interactions" """))! <= end);
        var page = await Dashboard();
        var handle = Regex.Match(page.Html, "name=\"client\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(handle);
        await Sql("""UPDATE "Interactions" SET "ExpiresAt"=now()-interval '1 minute' WHERE "Id" LIKE '%.%' """);
        using var late = await Send(first, "/connections", page.Cookie, new() { ["csrf"] = page.Csrf, ["client"] = handle });
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.DoesNotContain("Review access", (await Dashboard()).Html);
    }

    [Fact]
    public async Task RestartAfterExpiredCodeOffersOnlyTheLiveSession()
    {
        using var abandoned = await Finish(await Wizard());
        await Sql("""UPDATE "OpenIddictTokens" SET "ExpirationDate"=now()-interval '1 minute' """);
        using var current = await Finish(await Wizard());
        var token = await Redeem(second, QueryHelpers.ParseQuery(current.Headers.Location!.Query)["code"].ToString());
        var page = await Connections(Cookies(abandoned) + "; " + Cookies(current));
        Assert.Single(Regex.Matches(page.Html, "Sign out cli"));
        using var logout = await Send(first, "/connections", page.Cookie, new() { ["csrf"] = page.Csrf, ["logout"] = "yes" });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        await Both(token, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SameClientSessionsAreDistinguishableAndNewestCanBeRevokedIndependently()
    {
        using var older = await Finish(await Wizard());
        var firstToken = await Redeem(second, QueryHelpers.ParseQuery(older.Headers.Location!.Query)["code"].ToString());
        using var newer = await Finish(await Wizard());
        var secondToken = await Redeem(first, QueryHelpers.ParseQuery(newer.Headers.Location!.Query)["code"].ToString());
        var cookies = Cookies(older) + "; " + Cookies(newer);
        var page = await Connections(cookies);
        var labels = Regex.Matches(page.Html, "Sign out cli[^<]*");
        Assert.Equal(2, labels.Count);
        Assert.NotEqual(labels[0].Value, labels[1].Value);
        Assert.Contains("newest", labels[0].Value);
        using var logout = await Send(first, "/connections", page.Cookie, new() { ["csrf"] = page.Csrf, ["logout"] = "yes" });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        await Both(secondToken, HttpStatusCode.Unauthorized);
        await Both(firstToken, HttpStatusCode.OK);
        Assert.Single(Regex.Matches((await Connections(cookies)).Html, "Sign out cli"));
        using var revoked = await Revoke(second, firstToken);
        Assert.DoesNotContain("Sign out", (await Connections(cookies)).Html);
    }

    [Fact]
    public async Task RevokedParentDoesNotOfferSignOutForAnOtherwiseValidReference()
    {
        using var session = await Finish(await Wizard());
        var token = await Redeem(second, QueryHelpers.ParseQuery(session.Headers.Location!.Query)["code"].ToString());
        await Sql("""UPDATE "OpenIddictAuthorizations" SET "Status"='revoked' """);
        Assert.DoesNotContain("Sign out", (await Connections(Cookies(session))).Html);
        await Both(token, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(Client)]
    [InlineData(Document)]
    public async Task LogoutBeforeRedemptionInvalidatesThePendingCode(string client)
    {
        using var pending = await Finish(await Wizard(client));
        var code = QueryHelpers.ParseQuery(pending.Headers.Location!.Query)["code"].ToString();
        var page = await Connections(Cookies(pending));
        Assert.Contains($"Waiting for <bdi>{client}</bdi> to finish signing in", page.Html);
        Assert.Contains($"Cancel sign-in {client}", page.Html);
        Assert.DoesNotContain("Sign out", page.Html);
        using var logout = await Send(first, "/connections", page.Cookie, new() { ["csrf"] = page.Csrf, ["logout"] = "yes" });
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        using var denied = await Send(second, "/token", "", Redemption(code, client));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
    }

    [Fact]
    public async Task FailedRevocationRollsBackAndCanBeRetriedOnAnotherReplica()
    {
        using var finish = await Finish(await Wizard());
        var token = await Redeem(second, QueryHelpers.ParseQuery(finish.Headers.Location!.Query)["code"].ToString());
        var page = await Connections(Cookies(finish));
        var form = new Dictionary<string, string> { ["csrf"] = page.Csrf, ["logout"] = "yes" };
        await Sql("""ALTER TABLE "OpenIddictTokens" RENAME TO unavailable""");
        using var failure = await Send(first, "/connections", page.Cookie, form);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.Empty(await failure.Content.ReadAsStringAsync(Ct));
        Assert.False(failure.Headers.Contains("Set-Cookie"));
        Assert.Equal("valid", await Sql("""SELECT "Status" FROM "OpenIddictAuthorizations" """));
        await Sql("""ALTER TABLE unavailable RENAME TO "OpenIddictTokens" """);
        using var retried = await Send(second, "/connections", page.Cookie, form);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        await Both(token, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LogoutRacesRequestsAndOnlyRevokesTheSelectedSession(bool previous, bool both)
    {
        var unaffected = await Redeem(first, await Code());
        using var finish = await Finish(await Wizard());
        var session = Cookies(finish);
        const string current = "__Host-mcpgateway.";
        const string legacy = "__Host-koskino.";
        Assert.Contains(current, session);
        Assert.DoesNotContain(legacy, session);
        if (previous)
            session = (both ? session + "; " : "") + session.Replace(current, legacy);
        var token = await Redeem(second, QueryHelpers.ParseQuery(finish.Headers.Location!.Query)["code"].ToString());
        await Both(token, HttpStatusCode.OK);
        var page = await Connections(session);
        Assert.Contains("Sign out cli", page.Html);
        var form = new Dictionary<string, string> { ["csrf"] = page.Csrf, ["logout"] = "yes" };
        using var wrong = await Send(first, "/connections", page.Cookie, form, "https://foreign.example.org");
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        var racing = Enumerable.Range(0, 10).Select(async i =>
        {
            using var response = await Protocol(i % 2 == 0 ? first : second, token, "tools/list");
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized);
        }).ToArray();
        using var logout = await Send(first, "/connections", page.Cookie, form);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Contains("Signed out", await logout.Content.ReadAsStringAsync(Ct));
        var removed = logout.Headers.GetValues("Set-Cookie").Where(value => value.Contains("1970")).ToArray();
        Assert.Equal(previous, removed.Any(value => value.StartsWith(legacy)));
        Assert.Equal(!previous || both, removed.Any(value => value.StartsWith(current)));
        await Both(token, HttpStatusCode.Unauthorized);
        await Task.WhenAll(racing);
        await Both(unaffected, HttpStatusCode.OK);
        await Both(provider.AccessToken!, HttpStatusCode.OK);
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" WHERE "Status"='revoked' """));
        Assert.Equal(2L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Status"='revoked' """));
        using var replay = await Send(second, "/connections", page.Cookie, form);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    private static async Task<HttpResponseMessage> Protocol(HttpClient http, string token, string method, bool legacy = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("Authorization", "Bearer " + token);
        if (!legacy)
            request.Headers.Add("MCP-Method", method);
        if (method != "initialize")
            request.Headers.Add("MCP-Protocol-Version", legacy ? "2025-11-25" : "2026-07-28");
        var parameters = method == "initialize"
            ? """{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"independent","version":"1"}}"""
            : legacy ? "{}" : """
                {"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}
                """;
        var id = method == "notifications/initialized" ? "" : "\"id\":13,";
        request.Content = new StringContent($$"""
            {"jsonrpc":"2.0",{{id}}"method":"{{method}}","params":{{parameters}}}
            """, Encoding.UTF8, "application/json");
        return await http.SendAsync(request, Ct);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task DiscoveryAndEmptyCatalogSupportBothProtocolsAndBothBearers(bool legacy, bool direct)
    {
        var reference = await Redeem(first, await Code());
        var token = direct ? provider.AccessToken! : reference;
        using var response = await Protocol(first, token, legacy ? "initialize" : "server/discover", legacy);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = body.StartsWith('{') ? body : body.Split('\n').Single(line => line.StartsWith("data:"))[5..];
        var result = JsonNode.Parse(json)!["result"]!;
        Assert.NotNull(result);
        var info = legacy ? result["serverInfo"] : result["_meta"]!["io.modelcontextprotocol/serverInfo"];
        Assert.Equal("MCPGateway", info!["name"]!.ToString());
        Assert.Contains(Origin + "connections", result["instructions"]!.ToString());
        Assert.NotNull(result["capabilities"]!["tools"]);
        if (legacy)
        {
            Assert.Equal("2025-11-25", result["protocolVersion"]!.ToString());
            using var initialized = await Protocol(second, token, "notifications/initialized", true);
            Assert.Equal(HttpStatusCode.Accepted, initialized.StatusCode);
        }
        else
            Assert.Equal("2026-07-28", Assert.Single(result["supportedVersions"]!.AsArray())!.ToString());
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "Interactions" """));
        using var list = await Protocol(second, token, "tools/list", legacy);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("\"tools\":[]", await list.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "Interactions" """));
        Assert.DoesNotContain("Applications requesting access", (await Connections()).Html);
    }
}

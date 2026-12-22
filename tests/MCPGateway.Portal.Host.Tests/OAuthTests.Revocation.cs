using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private Task Both(string token, HttpStatusCode expected) =>
        Task.WhenAll(List(first, token, expected), List(second, token, expected));

    private static Task<HttpResponseMessage> Revoke(HttpClient http, string token, string client = Client) =>
        Send(http, "/revoke", "", new() { ["client_id"] = client, ["token"] = token });

    [Fact]
    public async Task OnlyThePresentingClientCanRevokeAnIndividualReference()
    {
        var token = await Redeem(second, await Code());
        await Both(token, HttpStatusCode.OK);
        using var foreign = await Revoke(first, token, Document);
        Assert.DoesNotContain(token, await foreign.Content.ReadAsStringAsync(Ct));
        await Both(token, HttpStatusCode.OK);
        using var revoked = await Revoke(first, token);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        await Both(token, HttpStatusCode.Unauthorized);
        Assert.Equal("valid", await Sql("""SELECT "Status" FROM "OpenIddictAuthorizations" """));
        Assert.Equal("revoked", await Sql("""SELECT "Status" FROM "OpenIddictTokens" WHERE "Type" LIKE '%access_token' """));
        await Both(provider.AccessToken!, HttpStatusCode.OK);
    }

    [Fact]
    public async Task RevokingOnlyTheParentInvalidatesEvenAWarmValidTokenOnBothReplicas()
    {
        var token = await Redeem(first, await Code());
        await Both(token, HttpStatusCode.OK);
        await Sql("""UPDATE "OpenIddictAuthorizations" SET "Status"='revoked' """);
        Assert.Equal("valid", await Sql("""SELECT "Status" FROM "OpenIddictTokens" WHERE "Type" LIKE '%access_token' """));
        await Both(token, HttpStatusCode.Unauthorized);
    }

    private async Task DisableDatabaseAsync()
    {
        // Keep only the test control connection. Even a reconnect must fail until recovery.
        await database.AllowConnectionsAsync(db.Database, false, Ct);
        await Sql("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()");
    }

    [Fact]
    public async Task DatabaseLossFailsClosedWithoutAnInteractiveChallengeOrJwtFallback()
    {
        var token = await Redeem(first, await Code());
        await Both(token, HttpStatusCode.OK);
        await DisableDatabaseAsync();
        await Both(token, HttpStatusCode.ServiceUnavailable);
        using var revoke = await Revoke(second, token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, revoke.StatusCode);
        await Both(provider.AccessToken!, HttpStatusCode.OK);
        await Both(provider.IdToken!, HttpStatusCode.Unauthorized);
        await database.AllowConnectionsAsync(db.Database, true, Ct);
        await Both(token, HttpStatusCode.OK);
    }

    [Fact]
    public async Task AnotherPortalCannotUseOrRevokeTheReferenceEvenWithTheSameClient()
    {
        var token = await Redeem(first, await Code());
        graph.Edit("defaults", f => f["callbackOrigin"] = Origin.TrimEnd('/'));
        graph.Edit("entra/west", p => p["proxy"] = JsonSerializer.SerializeToNode(new
        {
            clientId = Proxy,
            clientSecretFile = "proxy_secret",
            audience = "66666666-6666-4666-8666-666666666666",
            scopes = new[] { "mcp.access" }
        }));
        graph.Edit("portals/west", p =>
        {
            p["oauth"] = true;
            p["clients"] = new JsonObject { ["registered"] = new JsonArray(Client) };
        });
        await using var west = await StartAsync(graph, provider);
        west.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get("DirectEntra:west").ConfigurationManager = west.Services
                .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                .Get("DirectEntra:cloudflare-mcp").ConfigurationManager;
        using var http = Http(west);
        http.DefaultRequestHeaders.Host = "west.example.org";
        await List(http, token, HttpStatusCode.Unauthorized);
        await List(http, provider.AccessToken!, HttpStatusCode.Unauthorized);
        using var revoke = await Send(http, "/revoke", "", new() { ["client_id"] = Client, ["token"] = token },
            "https://west.example.org");
        await using var peer = await StartAsync(graph, provider);
        using var a = Http(west);
        using var b = Http(peer);
        await List(a, token, HttpStatusCode.OK);
        await List(b, token, HttpStatusCode.OK);
    }

    [Fact]
    public async Task PolicyCutoverRejectsBothExistingCredentials()
    {
        var token = await Redeem(first, await Code());
        await Both(token, HttpStatusCode.OK);
        await Both(provider.AccessToken!, HttpStatusCode.OK);
        await one.StopAsync(Ct);
        await two.StopAsync(Ct);
        graph.Edit("policies/engineering", p => p["anyRole"] = new JsonArray("Engineer"));
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        foreach (var app in new[] { a, b })
        {
            using var http = Http(app);
            await List(http, token, HttpStatusCode.Forbidden);
            await List(http, provider.AccessToken!, HttpStatusCode.Forbidden);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task EntraExpiryIsAnAbsoluteLimitAndRenewalRequiresFreshAuthorization()
    {
        provider.Lifetime = -1;
        var callback = await Begin(first, provider, Client);
        using var expired = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        provider.Lifetime = 60;
        var token = await Redeem(first, await Code());
        await Both(token, HttpStatusCode.OK);
        var end = new JsonWebToken(provider.AccessToken!).ValidTo;
        Assert.True((DateTime)(await Sql("""SELECT "ExpirationDate" FROM "OpenIddictTokens" WHERE "Type" LIKE '%access_token' """))! <= end);
        foreach (var app in new[] { one, two })
            app.Services.GetRequiredService<IOptionsMonitor<AuthenticationSchemeOptions>>()
                .Get("ReferenceBearer").TimeProvider = new Clock(end);
        await Both(token, HttpStatusCode.Unauthorized);
        using var refresh = await Send(first, "/token", "", new()
        {
            ["client_id"] = Client,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = token
        });
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        provider.Lifetime = 600;
        var renewed = await Redeem(second, await Code());
        Assert.Equal(3, provider.Exchanges);
        await Both(renewed, HttpStatusCode.OK);
        await Both(token, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ClientTimeoutDuringWizardCanRestartWithoutRedeemingAbandonedCode()
    {
        var abandoned = await Wizard();
        var restarted = await Wizard();
        using var callback = await Finish(abandoned);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Type" LIKE '%access_token' """));
        var old = QueryHelpers.ParseQuery(callback.Headers.Location!.Query)["code"];
        await Sql("""UPDATE "OpenIddictTokens" SET "ExpirationDate"=now()-interval '10 minutes' """);
        using var late = await Send(second, "/token", "", Redemption(old.ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        using var resumed = await Finish(restarted);
        var code = QueryHelpers.ParseQuery(resumed.Headers.Location!.Query)["code"];
        await Both(await Redeem(second, code.ToString()), HttpStatusCode.OK);
    }
}

using System.Net;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WizardRegressionStaleStepGuidesRestartAndPreservesCurrentGrant(bool expired)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var tokenCount = await Sql("""SELECT count(*) FROM "OpenIddictTokens" """);
        HttpResponseMessage response;
        if (expired)
        {
            var callback = await Connect(pair.A, pair.B, pair.Provider);
            await Sql("""UPDATE backend_auth.logins SET "ExpiresAt" = clock_timestamp()""");
            response = await Send(pair.B, callback.Path, callback.Cookies);
        }
        else
        {
            var page = await Consent(pair.A, pair.B);
            await Replace(pair.Grant);
            response = await Choose(pair.A, page, "keep");
        }
        using (response)
        {
            var html = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
            Assert.Contains("Restart login in your client", html);
            Assert.DoesNotContain("seeded-", html);
            Assert.DoesNotContain(provider.AccessToken!, html);
            Assert.DoesNotContain("/finish", html);
        }
        Assert.Equal(tokenCount, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
        Assert.Equal(1, pair.Provider.Exchanges);
        Assert.Equal(expired ? pair.Provider.Access : "seeded-same-token", (await pair.Grant.ReadAsync(Ct))!.Access(pair.Now));
    }

    [Theory]
    [InlineData("issuer", false)]
    [InlineData("empty", true)]
    [InlineData("both", false)]
    [InlineData("duplicate", true)]
    [InlineData("path", false)]
    [InlineData("principal", true)]
    public async Task WizardRegressionMalformedReturnRetiresOnlyItsOwnAttempt(string fault, bool existing)
    {
        BackendGraph();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider();
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        var grant = SearchGrant(left);
        if (existing)
            await Replace(grant);
        var initial = await grant.ReadAsync(Ct);
        var firstTab = await Connect(a, b, oauth);
        var secondTab = await Connect(b, a, oauth);
        foreach (var tab in new[] { firstTab, secondTab })
        {
            var path = fault switch
            {
                "issuer" => tab.Path.Split("&iss")[0],
                "path" => tab.Path.Replace("/signin-backend/search", "/signin-backend/other"),
                "principal" => tab.Path,
                "empty" => tab.Path.Replace("code=seeded-independent-code", "code="),
                "duplicate" => tab.Path + "&code=seeded-extra",
                _ => tab.Path + "&error=seeded-error"
            };
            var cookies = fault == "principal" ? tab.Cookies.Replace("__Host-portal-user=", "missing=") : tab.Cookies;
            using var invalid = await Send(b, path, cookies);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var replay = await Send(a, tab.Path, tab.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            var pending = tab == firstTab;
            var visit = await ManageAsync(b, a);
            Assert.Equal(pending, visit.Html.Contains("connection attempt is pending", StringComparison.Ordinal));
            Assert.Equal(existing || pending, visit.Html.Contains("Disconnect all clients", StringComparison.Ordinal));
            Assert.Equal(pending ? 1L : 0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
            var current = await grant.ReadAsync(Ct);
            Assert.Equal(initial?.Version, current?.Version);
            Assert.Equal(initial?.Approved, current?.Approved);
        }
        Assert.Equal(0, oauth.Exchanges);
    }
}

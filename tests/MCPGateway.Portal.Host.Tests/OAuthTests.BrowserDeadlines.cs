using System.Net;
using Microsoft.IdentityModel.JsonWebTokens;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    // Pause the final interaction insert. The trigger runs only on this test DB.
    private async Task<Npgsql.NpgsqlTransaction> BlockBrowserWrite(bool cutoff)
    {
        await Sql($"""
            CREATE FUNCTION stall_browser_write() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock(88913); RETURN NEW; END $$;
            CREATE TRIGGER pause_write BEFORE INSERT ON "Interactions"
            FOR EACH ROW WHEN ((NEW."Payload" = '') = {(cutoff ? "true" : "false")})
            EXECUTE FUNCTION stall_browser_write();
            """);
        var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("SELECT pg_advisory_xact_lock(88913)");
        return barrier;
    }

    [Theory]
    [InlineData("withdraw", false)]
    [InlineData("withdraw", true)]
    [InlineData("remove-portal", false)]
    [InlineData("remove-portal", true)]
    [InlineData("disconnect", false)]
    [InlineData("disconnect", true)]
    [InlineData("logout", false)]
    [InlineData("logout", true)]
    [InlineData("callback", false)]
    [InlineData("callback", true)]
    [InlineData("callback-result", false)]
    [InlineData("callback-result", true)]
    [InlineData("callback-ttl", false)]
    [InlineData("callback-ttl", true)]
    [InlineData("connect-ttl", false)]
    [InlineData("connect-ttl", true)]
    public async Task BrowserDeadlineAfterFinalInsert(string action, bool expire)
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        pair.Provider.Revoke = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        await pair.StartAsync();
        pair.Provider.Access = NextBearer;
        var ttl = action.EndsWith("-ttl", StringComparison.Ordinal);
        provider.Lifetime = ttl ? 600 : 45;
        Func<Task<HttpResponseMessage>> submit;
        var callback = action.StartsWith("callback", StringComparison.Ordinal);
        if (callback)
        {
            var step = await Connect(pair.A, pair.B, pair.Provider);
            submit = () => Send(pair.A, step.Path, step.Cookies);
        }
        else if (action == "logout")
        {
            var page = await ManageAsync(pair.A, pair.B, pair.Session);
            submit = () => SignOut(pair.A, page);
        }
        else
        {
            var tab = await Consent(pair.A, pair.B);
            submit = () => Choose(pair.A, tab, ttl ? "connect" : action);
        }

        var deadline = ttl ? pair.Original.StoredUntil.UtcDateTime : new JsonWebToken(provider.AccessToken!).ValidTo;
        pair.Clock.Advance((int)(deadline - pair.Now.UtcDateTime).TotalSeconds - 2);
        const string cutoffs = """SELECT string_agg(xmin::text, ',' ORDER BY "Id") FROM "Interactions" WHERE "Payload" = ''""";
        const string grantVersion = "SELECT xmin::text FROM backend_auth.named_grants";
        var fences = await Sql(cutoffs);
        var originalGrant = await Sql(grantVersion);
        await using var barrier = await BlockBrowserWrite(action is not ("connect-ttl" or "callback-result"));
        var running = submit();
        await WaitForGrantLocksAsync(1);
        pair.Clock.Advance(expire ? 4 : 1);
        await barrier.RollbackAsync(Ct);
        using var response = await running;
        var success = callback || action == "connect-ttl" ? HttpStatusCode.Redirect : HttpStatusCode.OK;
        Assert.Equal(expire ? HttpStatusCode.BadRequest : success, response.StatusCode);
        var original = await Sql("""SELECT "Status" FROM "OpenIddictAuthorizations" """);
        Assert.Equal(!expire && action == "logout" ? "revoked" : "valid", original);
        Assert.Equal(!expire && action == "connect-ttl" ? 1L : 0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.Equal(!expire && action == "disconnect" ? 0L : 1L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        if (expire)
        {
            Assert.Null(response.Headers.Location);
            Assert.Empty(pair.Provider.Revoked);
            Assert.Equal(fences, await Sql(cutoffs));
            Assert.Equal(originalGrant, await Sql(grantVersion));
            if (action == "logout")
                Assert.False(response.Headers.Contains("Set-Cookie"));
            if (!ttl)
                Assert.Equal(pair.Original.Approval, (await pair.Grant.ReadAsync(Ct))!.Approval);
            else
                Assert.Null(await pair.Grant.ReadAsync(Ct));
        }
        else if (action == "disconnect")
            Assert.Single(pair.Provider.Revoked);
        else if (callback)
            Assert.NotEqual(pair.Original.Generation, (await pair.Grant.ReadAsync(Ct))!.Generation);
        else if (action is "withdraw" or "remove-portal")
            Assert.False((await pair.Grant.ReadAsync(Ct))!.Approved);
        using var replay = await submit();
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(callback ? 2 : 1, pair.Provider.Exchanges);
        await WaitForGrantLocksAsync(0);
    }

    [Theory]
    [InlineData("challenge-grant", true)]
    [InlineData("challenge-grant", false)]
    [InlineData("challenge-handoff", true)]
    [InlineData("challenge-handoff", false)]
    [InlineData("resume-grant", true)]
    [InlineData("resume-grant", false)]
    public async Task BrowserDeadlineSharedConnect(string scenario, bool expire)
    {
        SharedBackends();
        var grantFirst = scenario != "challenge-handoff";
        if (grantFirst)
            graph.Edit("backends/search", b => b["backendSession"]!["storageTtl"] = "25s");
        var clock = new RefreshClock();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend };
        await using var left = await StartAsync(graph, provider, time: clock);
        await using var right = await StartAsync(graph, provider, time: clock);
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        var grant = SearchGrant(left);
        await Replace(grant);
        var original = (await grant.ReadAsync(Ct))!;
        var step = await SharedBackendChallenge(a, b);
        var url = step.Challenge;
        if (scenario == "resume-grant")
        {
            using var redirect = await Hop(a, url, step.Auth);
            url = oauth.Accept(redirect.Headers.Location!);
        }

        // Successful navigation replaces the incoming handle with provider
        // state or a resume handle. A failed insert must leave neither.
        const string handles = """SELECT count(*) FROM "Interactions" WHERE "Payload" <> ''""";
        const string expiry = """SELECT "ExpiresAt" FROM "Interactions" WHERE "Payload" <> ''""";
        Assert.Equal(1L, await Sql(handles));
        var deadline = grantFirst ? original.StoredUntil.UtcDateTime : (DateTime)(await Sql(expiry))!;
        clock.Advance((int)(deadline - clock.GetUtcNow().UtcDateTime).TotalSeconds - 2);
        Assert.NotNull(await grant.ReadAsync(Ct));
        await using var barrier = await BlockBrowserWrite(false);
        var running = Hop(b, url, step.Auth, expire ? 400 : 302);
        await WaitForGrantLocksAsync(1);
        clock.Advance(expire ? 4 : 1);
        await barrier.RollbackAsync(Ct);
        using var response = await running;
        using var replay = await Hop(a, url, step.Auth, 400);
        Assert.Equal(expire ? 0L : 1L, await Sql(handles));
        if (!expire)
        {
            var destination = scenario == "resume-grant" ? Origin + "backend/resume" : BackendAuthorize;
            Assert.Equal(destination, response.Headers.Location!.GetLeftPart(UriPartial.Path));
            if (grantFirst)
                Assert.Equal(deadline, await Sql(expiry));
        }
        if (expire && grantFirst)
        {
            Assert.Null(await grant.ReadAsync(Ct));
            Assert.False((await grant.InspectAsync(Ct))!.LoginPending);
        }
        else
            Assert.Equal(original.Version, (await grant.ReadAsync(Ct))!.Version);
        Assert.Equal(0, oauth.Exchanges);
        Assert.Empty(oauth.Revoked);
        await WaitForGrantLocksAsync(0);
    }

    [Fact]
    public async Task BrowserDeadlineCutoffTimeoutRetiresOnlyFailedCallback()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var other = await Connect(pair.B, pair.A, pair.Provider, Document);
        const string loginId = "SELECT \"Id\" FROM backend_auth.logins";
        var survivor = await Sql(loginId);
        var pending = await Connect(pair.A, pair.B, pair.Provider);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        await using var barrier = await db.BeginTransactionAsync(Ct);
        await Sql("""SELECT 1 FROM "Interactions" WHERE "Id" LIKE 'connection:%' FOR UPDATE""");
        var running = Send(pair.A, pending.Path, pending.Cookies);
        await WaitForGrantLocksAsync(1);
        using var failed = await running.WaitAsync(TimeSpan.FromSeconds(8), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Null(failed.Headers.Location);
        await barrier.RollbackAsync(Ct);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.Equal(survivor, await Sql(loginId));
        Assert.Contains("Sign-in pending for oauth:" + Document + ".", (await ManageAsync(pair.B, pair.A)).Html);
        Assert.Equal(pair.Original.Approval, (await pair.Grant.ReadAsync(Ct))!.Approval);
        using var replay = await Send(pair.B, pending.Path, pending.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(2, pair.Provider.Exchanges);
        using var declined = await Send(pair.B, other.Path.Replace("code=seeded-independent-code", "error=access_denied"), other.Cookies);
        Assert.Equal(HttpStatusCode.Redirect, declined.StatusCode);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.DoesNotContain("Sign-in pending", (await ManageAsync(pair.B, pair.A)).Html);
        Assert.Equal(pair.Original.Version, (await pair.Grant.ReadAsync(Ct))!.Version);
        Assert.Equal(2, pair.Provider.Exchanges);
        await WaitForGrantLocksAsync(0);
    }
}

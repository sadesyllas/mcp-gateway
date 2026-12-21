using System.Net;
using MCPGateway.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private async Task<(string Cookies, string Html)> ManageAsync(HttpClient a, HttpClient b, string session = "")
    {
        var callback = await Begin(a, provider, null);
        using var page = await Send(b, callback.Path, callback.Cookies + "; " + session);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("seeded-", html);
        return (Cookies(page) + "; " + session, html);
    }

    private async Task CancelPending(RefreshPair pair, bool logout)
    {
        var page = await ManageAsync(pair.A, pair.B, pair.Session);
        using var result = logout
            ? await Send(pair.A, "/connections", page.Cookies, new() { ["csrf"] = Field(page.Html), ["logout"] = "yes" })
            : await Choose(pair.A, (page.Cookies, Field(page.Html.Split(BackendForm).Last())), "disconnect");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Contains(logout ? "Signed out" : "Disconnected locally", await result.Content.ReadAsStringAsync(Ct));
        Assert.Equal(logout ? 1L : 0L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" WHERE "Status" = 'revoked' """));
        Assert.Equal(logout ? 1L : 0L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WizardCancelsConcurrentCallbacksFormsAndFirstLogins(bool logout)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        if (!logout)
            Assert.True(await pair.Grant.RemoveAsync(pair.Original.Generation, Ct));
        var direct = provider.AccessToken!;
        await List(pair.A, direct, HttpStatusCode.OK);
        var manual = await ManageAsync(pair.A, pair.B);
        var otherTab = await Consent(pair.B, pair.A);
        var callback = await Connect(pair.A, pair.B, pair.Provider);
        pair.Provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Provider.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = Send(pair.B, callback.Path, callback.Cookies);
        await pair.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        var queued = await Connect(pair.B, pair.A, pair.Provider);
        await CancelPending(pair, logout);
        pair.Provider.Stall.SetResult();
        using var late = await active;
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        using var cancelled = await Send(pair.A, queued.Path, queued.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, cancelled.StatusCode);
        using var stale = await Choose(pair.B, otherTab, "connect");
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        if (logout)
        {
            using var confirm = await Send(pair.B, "/connections", manual.Cookies,
                new() { ["csrf"] = Field(manual.Html), ["client"] = Field(manual.Html, "client") });
            Assert.Equal(HttpStatusCode.BadRequest, confirm.StatusCode);
            Assert.Equal(pair.Original.Version, (await pair.Grant.ReadAsync(Ct))!.Version);
            await List(pair.B, pair.Reference, HttpStatusCode.Unauthorized);
            await List(pair.B, direct, HttpStatusCode.OK);
        }
        else
        {
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            Assert.Empty((await WireBackend.SendAsync(pair.B, pair.Reference))["result"]!["tools"]!.AsArray());
        }
        Assert.Equal(2, pair.Provider.Exchanges);
        Assert.Empty(pair.Target.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WizardDuringRefreshAndContinuationStopsDispatch(bool logout)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Target.Reply = (message, _) => message.Method == "tools/call" ? Prompt(1, "seeded-step") : null;
        var step = (await Call(pair.A, pair.Reference))["result"]!;
        Assert.Single(pair.Target.Calls);
        pair.Clock.Advance(61);
        Assert.Contains("Access token expired", (await ManageAsync(pair.A, pair.B)).Html);
        Assert.Empty(pair.Provider.Submitted);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.StallUntil(release);
        var running = Call(pair.B, pair.Reference);
        await pair.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        Assert.Contains("Temporarily unverifiable", (await ManageAsync(pair.A, pair.B)).Html);
        await CancelPending(pair, logout);
        release.SetResult();
        Assert.NotNull((await running)["error"]);
        Assert.Single(pair.Provider.Submitted);
        if (logout)
        {
            Assert.Equal(NextBearer, (await pair.Grant.ReadAsync(Ct))!.Access(pair.Now));
            await WireBackend.SendAsync(pair.A, pair.Reference, "find__search", expected: HttpStatusCode.Unauthorized,
                edit: p => p["requestState"] = step["requestState"]!.DeepClone());
            var reentry = await Consent(pair.A, pair.B);
            using var kept = await Choose(pair.A, reentry, "keep");
            var token = await CompleteLogin(pair.B, kept, reentry.Cookies);
            Assert.Single((await WireBackend.SendAsync(pair.A, token))["result"]!["tools"]!.AsArray());
            Assert.NotNull((await Call(pair.A, token, step, 2))["error"]);
        }
        else
        {
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            Assert.NotNull((await Call(pair.B, pair.Reference, step, 2))["error"]);
            Assert.Empty((await WireBackend.SendAsync(pair.A, pair.Reference))["result"]!["tools"]!.AsArray());
        }
        Assert.Single(pair.Target.Calls);
    }

    [Fact]
    public async Task WizardAbandonedFinishCanRestartAndLogoutCancelsTheNewFinish()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        async Task<(string Csrf, string Cookie)> FinishTab()
        {
            var tab = await Consent(pair.A, pair.B);
            using var kept = await Choose(pair.A, tab, "keep");
            var html = await kept.Content.ReadAsStringAsync(Ct);
            Assert.Contains("restart login", html);
            return (Field(html), Cookies(kept) + "; " + tab.Cookies);
        }
        var abandoned = await FinishTab();
        await Sql("""UPDATE "Interactions" SET "ExpiresAt" = clock_timestamp()""");
        using var expired = await Send(pair.B, "/finish", abandoned.Cookie, new() { ["csrf"] = abandoned.Csrf, ["action"] = "finish" });
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        var next = await FinishTab();
        await CancelPending(pair, true);
        using var late = await Send(pair.A, "/finish", next.Cookie, new() { ["csrf"] = next.Csrf, ["action"] = "finish" });
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" """));
        Assert.Equal(pair.Original.Version, (await pair.Grant.ReadAsync(Ct))!.Version);
        pair.Clock.Advance(301);
        Assert.Contains("Expired. Needs sign-in.", (await ManageAsync(pair.A, pair.B)).Html);
    }

    [Theory]
    [InlineData(true, RevokeEndpoint)]
    [InlineData(false, RevokeEndpoint)]
    [InlineData(true, "https://foreign.example.org/revoke")]
    public async Task WizardDisconnectUsesOnlyTrustedRevocationAndProtectsAllSignals(bool refresh, string endpoint)
    {
        BackendGraph();
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using var oauth = new IndependentProvider
        {
            IssueRefresh = refresh,
            Revocation = RevokeEndpoint,
            Revoke = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
        };
        await using (var left = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        await using (var right = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            oauth.Attach(left);
            oauth.Attach(right);
            using var a = Http(left);
            using var b = Http(right);
            var callback = await Connect(a, b, oauth);
            using var accepted = await Send(b, callback.Path, callback.Cookies);
            using var receipt = await Receipt(a, accepted, callback.Cookies);
            var token = await CompleteLogin(b, receipt, callback.Cookies);
            var privateClient = provider.AccessToken!;
            oauth.Revocation = endpoint;
            using var management = await Choose(b, await Consent(a, b), "disconnect");
            var result = await management.Content.ReadAsStringAsync(Ct);
            Assert.Equal(HttpStatusCode.OK, management.StatusCode);
            Assert.Contains("Disconnected locally", result);
            Assert.Contains("Authorize MCPGateway", result);
            Assert.DoesNotContain("Your connections", result);
            Assert.DoesNotContain("Access updated", result);
            Assert.DoesNotContain("seeded-", result);
            if (endpoint == RevokeEndpoint)
            {
                Assert.Contains("accepted revocation", result);
                Assert.Equal(refresh ? FirstRefresh : oauth.Access, Assert.Single(oauth.Revoked));
            }
            else
            {
                Assert.Contains("revocation unavailable", result);
                Assert.Empty(oauth.Revoked);
            }
            Assert.Equal(1, oauth.Registrations);
            Assert.Null(await SearchGrant(left).ReadAsync(Ct));
            Assert.Empty((await WireBackend.SendAsync(b, token))["result"]!["tools"]!.AsArray());
            Assert.DoesNotContain(token, receiver.Raw);
            Assert.DoesNotContain(privateClient, receiver.Raw);
        }
        Assert.Contains("Disconnect", receiver.Raw);
        Assert.Contains("ProviderRevocation", receiver.Raw);
        foreach (var secret in new[] { "seeded-", oauth.Challenge!, oauth.Proof!, provider.AccessToken!, provider.UserId })
            Assert.DoesNotContain(secret, receiver.Raw);
    }

    [Fact]
    public async Task WizardDirectSelectionWalksAllBackendsAndWithdrawsOnlyTheSelectedClient()
    {
        var original = await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        SharedGraph();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read") };
        await target.StartAsync();
        using var a = Http(left);
        using var b = Http(right);
        foreach (var id in new[] { "alpha", "middle", "beta" })
        {
            target.Attach(left, id);
            target.Attach(right, id);
        }
        foreach (var id in new[] { "alpha", "middle", "beta" })
            await Replace(left.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", id, SearchCaller()));
        Assert.Equal(3, (await WireBackend.SendAsync(b, original))["result"]!["tools"]!.AsArray().Count);
        var manual = await ManageAsync(a, b);
        Assert.DoesNotContain("Allow this client", manual.Html);
        Assert.DoesNotContain("""value="connect" """, manual.Html);
        foreach (var approve in new[] { true, false })
        {
            var initial = await WireBackend.SendAsync(a, direct, legacy: true);
            Assert.Equal(approve ? 0 : 2, initial["result"]!["tools"]!.AsArray().Count);
            var page = await ManageAsync(a, b);
            using var selected = await Send(a, "/connections", page.Cookies,
                new() { ["csrf"] = Field(page.Html), ["client"] = Field(page.Html, "client") });
            var cookies = page.Cookies + "; " + Cookies(selected);
            var html = await selected.Content.ReadAsStringAsync(Ct);
            foreach (var id in new[] { "alpha", "middle", "beta" })
            {
                Assert.Contains("<h2>" + id, html);
                Assert.Contains(Proxy, html);
                var action = id == "middle" ? "skip" : approve ? "approve" : "withdraw";
                using var step = await Choose(id == "middle" ? a : b, (cookies, Field(html)), action);
                Assert.Equal(HttpStatusCode.OK, step.StatusCode);
                html = await step.Content.ReadAsStringAsync(Ct);
                cookies += "; " + Cookies(step);
            }
            Assert.Contains("List tools again", html);
            Assert.DoesNotContain("/finish", html);
            var listing = await WireBackend.SendAsync(b, direct);
            Assert.Equal(approve ? 2 : 0, listing["result"]!["tools"]!.AsArray().Count);
            Assert.Equal(3, (await WireBackend.SendAsync(a, original))["result"]!["tools"]!.AsArray().Count);
        }
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" """));
        Assert.Equal(3L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
    }
}

using System.Net;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(Document)]
    [InlineData(null)]
    public async Task WizardRegressionWithdrawalFencesOnlyThatClientsEarlierChoicesAndReplacements(string? client)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        var direct = provider.AccessToken!;
        async Task<(string Cookies, string Csrf)> Tab()
        {
            if (client == null)
                await WireBackend.SendAsync(pair.A, direct);
            return await Consent(pair.B, pair.A, client);
        }

        var staleApproval = await Tab();
        var consent = await Tab();
        using var approval = await Choose(pair.B, consent, "approve");
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var bearer = client == null ? direct : await CompleteLogin(pair.A, approval, consent.Cookies, client);
        Assert.Single((await WireBackend.SendAsync(pair.B, bearer))["result"]!["tools"]!.AsArray());
        var staleChoice = await Tab();
        var reconnect = await Tab();
        using var redirect = await Choose(pair.A, reconnect, "connect");
        var callback = new Uri(pair.Provider.Accept(redirect.Headers.Location!));
        pair.Provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Provider.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = Send(pair.B, callback.PathAndQuery, Cookies(redirect) + "; " + reconnect.Cookies);
        await pair.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);

        var independent = await Connect(pair.A, pair.B, pair.Provider);
        var independentChoice = await Consent(pair.A, pair.B);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        using var withdrawal = await Choose(pair.A, await Tab(), "withdraw");
        pair.Provider.Stall.SetResult();
        Assert.Equal(HttpStatusCode.OK, withdrawal.StatusCode);
        using var late = await exchange;
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        using var replayed = await Choose(pair.B, staleApproval, "approve");
        Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
        using var stale = await Choose(pair.A, staleChoice, "connect");
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(2, pair.Provider.Exchanges);
        Assert.Equal(pair.Original.Version, (await pair.Grant.ReadAsync(Ct))!.Version);
        Assert.False((await SearchGrant(pair.Left, client).ReadAsync(Ct))!.Approved);
        Assert.Empty((await WireBackend.SendAsync(pair.A, bearer))["result"]!["tools"]!.AsArray());
        Assert.NotNull((await Call(pair.B, bearer))["error"]);
        Assert.Empty(pair.Target.Calls);

        using var kept = await Choose(pair.B, independentChoice, "keep");
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        using var denied = await Send(pair.A, independent.Path.Replace("code=seeded-independent-code",
            "error=access_denied"), independent.Cookies);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.NotNull((await Call(pair.A, pair.Reference))["result"]);
        Assert.Single(pair.Target.Calls);
        using var fresh = await Choose(pair.B, await Tab(), "approve");
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.NotNull((await Call(pair.A, bearer))["result"]);
        Assert.Equal(2, pair.Target.Calls.Count());
        Assert.Equal(pair.Original.Version, (await pair.Grant.ReadAsync(Ct))!.Version);
    }
}

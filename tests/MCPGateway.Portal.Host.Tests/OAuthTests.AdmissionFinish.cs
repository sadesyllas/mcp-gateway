using System.Net;
using MCPGateway.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AdmissionProtectsReferencesDuringKeepCallsAndFinish(bool sameOwners, bool blockIssuance)
    {
        var owners = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var tokens = new List<string>();
        foreach (var owner in owners)
        {
            provider.UserId = owner;
            tokens.Add(await Redeem(first, await Code()));
        }
        provider.UserId = Guid.NewGuid().ToString();
        var reference = await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        var independent = provider.UserId;
        var pendingCode = await Code();

        BackendGraph();
        AddFixedBackend();
        AddHealthyBackend();
        ImpactGraph(1);
        await using var target = new WireBackend();
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        foreach (var app in new[] { left, right })
            foreach (var backend in new[] { "issues", "search", "healthy" })
                target.Attach(app, backend);
        using var a = Http(left);
        using var b = Http(right);
        var keeps = new List<(string Cookies, string Csrf)>();
        var forms = new List<(string Cookies, string Csrf)>();
        foreach (var owner in owners)
        {
            provider.UserId = owner;
            var grant = SearchGrant(left);
            await Replace(grant);
            var generation = (await grant.ReadAsync(Ct))!.Generation;
            Assert.True(await ImpactWest(right).ApproveAsync(generation, Ct));
            keeps.Add(await Consent(b, a));

            if (!sameOwners)
                provider.UserId = Guid.NewGuid().ToString();
            for (var i = 0; i < 3; i++)
            {
                var tab = await Consent(a, b);
                using var firstStep = await Choose(b, tab, sameOwners ? "keep" : "skip");
                var cookies = tab.Cookies + "; " + Cookies(firstStep);
                using var last = await Choose(a, (cookies, Field(await firstStep.Content.ReadAsStringAsync(Ct))), "skip");
                var html = await last.Content.ReadAsStringAsync(Ct);
                Assert.Contains("Finish", html);
                forms.Add((cookies + "; " + Cookies(last), Field(html)));
            }
        }

        Task<HttpResponseMessage> Submit(HttpClient host, int i, string action = "finish") =>
            Send(host, "/finish", forms[i].Cookies, new() { ["action"] = action, ["csrf"] = forms[i].Csrf });

        // First reproduce the original stall exactly. Then also force a pause at
        // code insertion to measure the ceiling even when issuance itself stalls.
        provider.UserId = independent;
        await using var hold = blockIssuance ? await BlockTokenInsert() : await db.BeginTransactionAsync(Ct);
        await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
        await Replace(right.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "healthy", SearchCaller()));
        var waiting = keeps.Select(tab => Choose(a, tab, "keep")).ToArray();
        await WaitForGrantLocksAsync(4);
        var calls = Enumerable.Range(0, 16).Select(i => WireBackend.SendAsync(a, tokens[i % 4], Managed)).ToArray();
        await WaitForGrantLocksAsync(20);
        var submissions = Enumerable.Range(0, 12).Select(i => Submit(a, i)).ToArray();
        var refused = new List<int>();
        if (blockIssuance)
        {
            await WaitForGrantLocksAsync(24);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            while (submissions.Count(t => t.IsCompleted) < 8)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(8, submissions.Count(t => t.IsCompletedSuccessfully));
            foreach (var task in submissions.Where(t => t.IsCompleted))
                Assert.Equal(HttpStatusCode.TooManyRequests, (await task).StatusCode);
            await AssertRefused(Submit(a, 0, "cancel"));
            await AssertRefused(Send(a, "/token", "", Redemption(pendingCode)));
            await AssertRefused(Revoke(a, reference));
        }
        else
            await Task.WhenAll(submissions).WaitAsync(TimeSpan.FromSeconds(2), Ct);

        async Task Independent()
        {
            Assert.Equal("MCPGateway ready", await a.GetStringAsync("/health/ready", Ct));
            Assert.NotNull((await WireBackend.SendAsync(a, reference, discover: true))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(a, reference, Fixed))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(a, direct, Fixed))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(a, reference, "healthy__search"))["result"]);
            var tools = (await WireBackend.SendAsync(a, reference))["result"]!["tools"]!.AsArray();
            Assert.Equal(["healthy__search", Fixed], tools.Select(t => t!["name"]!.ToString()));
        }

        await Independent().WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.DoesNotContain(target.Calls, message => message.Host == "search.example.org");
        await WaitForGrantLocksAsync(blockIssuance ? 24 : 20);
        await hold.RollbackAsync(Ct);

        foreach (var response in await Task.WhenAll(waiting))
        {
            using (response)
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.All(await Task.WhenAll(calls), result => Assert.NotNull(result["result"]));
        Assert.Equal(16, target.Calls.Count(m => m.Host == "search.example.org"));
        for (var i = 0; i < submissions.Length; i++)
        {
            using var response = await submissions[i];
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await AssertRefused(submissions[i]);
                refused.Add(i);
                using var accepted = await Submit(b, i);
                Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
            }
            else
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            using var replay = await Submit(a, i);
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        }
        if (blockIssuance)
            Assert.Equal(8, refused.Count);
        await Redeem(b, pendingCode);
        using var revoked = await Revoke(b, reference);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        await WireBackend.SendAsync(a, reference, Fixed, expected: HttpStatusCode.Unauthorized);
        await WaitForGrantLocksAsync(0);
    }
}

using System.Text.Json.Nodes;
using MCPGateway.Core;
using MCPGateway.Grants;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class GrantTests
{
    private async Task ChoiceGraph(int cap)
    {
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = cap);
        foreach (var portal in new[] { "east", "west" })
            graph.Edit("portals/" + portal, p => p["backends"] = JsonNode.Parse("""
                [{"backend":"alpha","choice":{"id":"primary","allNames":true,"allowCreate":true}},
                 {"backend":"alpha","prefix":"archive","choice":{"id":"secondary","names":["one","two"]}},
                 {"backend":"alpha","prefix":"fixed","connection":"work"}]
                """));
        revisions = new MappingRevisions(graph.Load());
        await PublishAsync();
    }

    private IGrantStore Replica() => new PostgresGrantStore(options, ring, graph.Load(), clock, revisions);

    [Theory]
    [InlineData("one", 2)]
    [InlineData("two", 1)]
    public async Task ChoiceRacesReserveOneNameAndOneSlotUntilCancellationOrExpiry(string competitor, int cap)
    {
        await ChoiceGraph(cap);
        var left = Replica();
        var right = Replica();
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        Task<ConnectionChoices> Current(CallerContext caller) => right.ChoicesAsync("east", "alpha", caller, ":primary", Ct);
        var first = (await Current(user)).Current with { Creating = true };
        var east = left.Open("east", "alpha", user, "one", first);
        var west = right.Open("west", "alpha", OtherClient, competitor, first);
        var attempts = await Task.WhenAll(east.BeginAsync("a", "verifier", Ct), west.BeginAsync("b", "verifier", Ct));
        var state = Assert.Single(attempts.OfType<string>());
        var winner = attempts[0] == null ? west : east;
        var browser = attempts[0] == null ? "b" : "a";
        Assert.Equal(1, (await Current(user)).Used);
        Assert.Equal(0, (await Current(other)).Used);
        var independent = right.Open("east", "alpha", other, "one", first);
        Assert.NotNull(await independent.BeginAsync("other", "verifier", Ct));
        var late = await winner.TakeAsync(browser, state, Ct);
        Assert.NotNull(late);
        Assert.True(await winner.CancelLoginsAsync(Ct));
        Assert.Equal(0, (await Current(user)).Used);
        Assert.Equal(1, (await Current(other)).Used);
        var abandoned = await Pending(east);
        Assert.False(await late.CommitAsync(Tokens(), ["read"], null, Ct));
        await abandoned.AbandonAsync(Ct);
        Assert.Equal(0, (await Current(user)).Used);
        var expired = await Pending(east);
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(0, (await Current(user)).Used);
        Assert.Equal(0, (await Current(other)).Used);
        var fresh = await Pending(east);
        Assert.False(await expired.CommitAsync(Tokens(), ["read"], null, Ct));
        Assert.True(await fresh.CommitAsync(Tokens(), ["read"], "account-one", Ct));
        Assert.False(await fresh.CommitAsync(Tokens(), ["read"], null, Ct));
        var result = await Current(user);
        Assert.Equal("one", result.Current.Name);
        Assert.Equal(1, result.Used);
        var selected = right.Open("east", "alpha", user, "one", result.Current);
        var live = await selected.ReadAsync(Ct);
        Assert.Equal("account-one", live!.Account);
        Assert.True(await selected.RemoveAsync(live.Generation, Ct));
        Assert.Equal(0, (await Current(user)).Used);
        Assert.Null((await Current(user)).Current.Name);
        Assert.True(await (await Pending(east)).CommitAsync(Tokens(), ["read"], null, Ct));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty((await Current(user)).Available);
    }

    [Fact]
    public async Task ChoiceMappingsCannotBothClaimTheSameSavedAccount()
    {
        await ChoiceGraph(1);
        var left = Replica();
        var right = Replica();
        var origin = (await left.ChoicesAsync("west", "alpha", user, ":primary", Ct)).Current;
        var saved = left.Open("west", "alpha", user, "one", origin with { Creating = true });
        Assert.True(await (await Pending(saved)).CommitAsync(Tokens(), ["read"], "one", Ct));
        var generation = (await saved.InspectAsync(Ct))!.Grant!.Generation;
        var a = (await left.ChoicesAsync("east", "alpha", user, ":primary", Ct)).Current;
        var b = (await right.ChoicesAsync("east", "alpha", user, ":secondary", Ct)).Current;
        var winners = await Task.WhenAll(
            left.Open("east", "alpha", user, "one", a).ApproveAsync(generation, Ct),
            right.Open("east", "alpha", user, "one", b).ApproveAsync(generation, Ct));
        Assert.Single(winners, result => result);
        foreach (var mapping in new[] { a.Mapping, b.Mapping })
        {
            var choices = await left.ChoicesAsync("east", "alpha", user, mapping, Ct);
            Assert.Equal(1, choices.Used);
            Assert.Equal(winners[mapping == a.Mapping ? 0 : 1], choices.Current.Name == "one");
        }
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("withdraw")]
    [InlineData("replace")]
    [InlineData("disconnect")]
    public async Task ChoiceSwitchDuringProviderWorkCannotUndoLaterDecisions(string intervening)
    {
        await ChoiceGraph(2);
        var left = Replica();
        var right = Replica();
        Task<ConnectionChoices> Current() => right.ChoicesAsync("east", "alpha", user, ":primary", Ct);
        var initial = (await Current()).Current;
        var first = left.Open("east", "alpha", user, "one", initial with { Creating = true });
        Assert.True(await (await Pending(first)).CommitAsync(Tokens(), ["read"], "one", Ct));
        var selected = (await Current()).Current;
        var prior = right.Open("east", "alpha", user, "one", selected);
        var observed = (await prior.InspectAsync(Ct))!;
        var original = observed.Grant!;
        var next = left.Open("east", "alpha", user, "two", selected with
        {
            Creating = true,
            Version = original.Version,
            Impact = observed.Portals.Single(p => p.Authority == "east.example.org")
        });
        var inFlight = await Pending(next);
        Assert.Equal(2, (await Current()).Used);
        Assert.True(intervening switch
        {
            "logout" => await prior.CancelLoginsAsync(Ct),
            "withdraw" => await prior.WithdrawAsync(original.Generation, Ct),
            "replace" => await (await Pending(prior)).CommitAsync(Tokens(), ["read"], "replacement", Ct),
            "disconnect" => await prior.RemoveAsync(original.Generation, Ct),
            _ => throw new InvalidOperationException()
        });
        Assert.False(await inFlight.CommitAsync(Tokens(), ["read"], "two", Ct));
        var remaining = await Current();
        Assert.Equal(intervening == "disconnect" ? 0 : 1, remaining.Used);
        Assert.Equal(intervening == "disconnect" ? null : "one", remaining.Current.Name);
        Assert.DoesNotContain("two", remaining.Available);
    }

    [Fact]
    public async Task ChoiceSwitchRechecksImpactFencesApprovalsAndPreservesReachableNames()
    {
        await ChoiceGraph(2);
        var a = Replica();
        var b = Replica();
        Task<ConnectionChoices> Current() => b.ChoicesAsync("east", "alpha", user, ":primary", Ct);
        var first = (await Current()).Current;
        var west = (await b.ChoicesAsync("west", "alpha", user, ":primary", Ct)).Current;
        var secondary = (await b.ChoicesAsync("east", "alpha", user, ":secondary", Ct)).Current;
        Assert.Throws<InvalidOperationException>(() => a.Open("east", "alpha", user, "work", first));
        Assert.Throws<InvalidOperationException>(() => a.Open("east", "alpha", user, "forged", secondary));
        foreach (var identity in new[] { user.Identity with { IsApplication = true }, user.Identity with { TenantId = Guid.NewGuid() } })
            Assert.Throws<InvalidOperationException>(() => a.Open("east", "alpha", user with { Identity = identity }, "one", first));
        Assert.Null(await a.Open("east", "alpha", user, "one", secondary with { Creating = true }).BeginAsync("browser", "v", Ct));
        async Task Create(string portal, string name, ConnectionChoices.Preference initial)
        {
            var grant = a.Open(portal, "alpha", user, name, initial with { Creating = true });
            Assert.True(await (await Pending(grant)).CommitAsync(Tokens(name), ["read"], name, Ct));
        }
        await Create("east", "one", first);
        await Create("west", "two", west);
        var primary = (await Current()).Current;
        var old = a.Open("east", "alpha", user, "one", primary);
        var second = b.Open("east", "alpha", OtherClient, "one", primary);
        var before = (await old.ReadAsync(Ct))!;
        var target = b.Open("east", "alpha", user, "two", primary);
        var generation = (await target.InspectAsync(Ct))!.Grant!.Generation;
        async Task<ConnectionChoices.Preference> Confirm()
        {
            var status = (await old.InspectAsync(Ct))!;
            return (await Current()).Current with
            {
                Version = status.Grant!.Version,
                Impact = status.Portals.Single(p => p.Authority == "east.example.org")
            };
        }
        var original = await Confirm();
        IBackendGrant Switch(ConnectionChoices.Preference prior) => b.Open("east", "alpha", user, "two", prior);
        Assert.True(await second.ApproveAsync(before.Generation, Ct));
        Assert.False(await Switch(original).ApproveAsync(generation, Ct));
        var both = await Confirm();
        Assert.True(await second.WithdrawAsync(before.Generation, Ct));
        Assert.False(await Switch(both).ApproveAsync(generation, Ct));
        var stale = await Confirm();
        Assert.True(await Rotate(old, before.Version, Tokens("renewed")));
        Assert.False(await Switch(stale).ApproveAsync(generation, Ct));
        var pending = await Pending(old);
        var consent = await Confirm();
        var outcomes = await Task.WhenAll(Switch(consent).ApproveAsync(generation, Ct),
            a.Open("east", "alpha", OtherClient, "two", consent).ApproveAsync(generation, Ct));
        Assert.Single(outcomes, x => x);
        Assert.False(await pending.CommitAsync(Tokens(), ["read"], null, Ct));
        Assert.Null(await old.ReadAsync(Ct));
        Assert.Null(await second.ReadAsync(Ct));
        Assert.Equal("two", (await Current()).Current.Name);
        Assert.Equal(2, (await Current()).Used);
        Assert.Equal(["one"], (await b.ChoicesAsync("east", "alpha", user, ":secondary", Ct)).Available);
        var otherMapping = a.Open("east", "alpha", user, "two", secondary);
        Assert.False(await otherMapping.ApproveAsync(generation, Ct));
        var previous = b.Open("east", "alpha", user, "one", secondary);
        Assert.True(await previous.ApproveAsync(before.Generation, Ct));
        Assert.Equal(["two"], (await Current()).Available);
        Assert.Equal(2, await db.Grants.CountAsync(Ct));
    }
}

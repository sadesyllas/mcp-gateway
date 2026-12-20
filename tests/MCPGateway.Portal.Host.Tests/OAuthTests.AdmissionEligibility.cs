using System.Net;
using MCPGateway.Configuration;
using MCPGateway.Observability;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdmissionOnlyReportsBusyForEligibleCallersAndPreservesFormState(bool relay)
    {
        var identities = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var users = new List<string>();
        foreach (var identity in identities)
        {
            provider.UserId = identity;
            await Code();
            users.Add(provider.AccessToken!);
        }
        var unapproved = await Redeem(first, await Code());
        if (relay)
        {
            EnableForms();
            WireBackend.Relay(graph);
        }
        else
            BackendGraph();
        await using var target = new WireBackend { Reply = AskOnce };
        await target.StartAsync();
        await using var portal = await StartAsync(graph, provider);
        target.Attach(portal);
        using var client = Http(portal);
        var definition = portal.Services.GetRequiredService<PortalConfiguration>().Portals[Host];
        var health = portal.Services.GetRequiredService<CatalogHealth>();

        foreach (var identity in identities)
        {
            provider.UserId = identity;
            if (!relay)
                await Replace(SearchGrant(portal, null));
        }
        var approved = users.Last();
        var workload = await WorkloadAsync();
        var pending = (await Call(client, approved))["result"];
        Assert.NotNull(pending?["requestState"]);
        target.Reply = null;
        target.Messages.Clear();

        async Task Skipped(string token)
        {
            var list = await WireBackend.SendAsync(client, token);
            Assert.Empty(list["result"]!["tools"]!.AsArray());
            var call = await WireBackend.SendAsync(client, token, Managed);
            if (token == unapproved && !relay)
                AssertReconnect(call);
            else
                Assert.Equal("Tool unavailable.", call["error"]!["message"]!.ToString());
            Assert.False(health.IsDegraded(definition));
        }

        await Skipped(workload);
        await Skipped(unapproved);
        var barrier = new Barrier(16);
        target.Intercept = async (message, http, _) =>
        {
            if (message.Method == "tools/call")
                await barrier.EnterAsync(http.RequestAborted);
            return false;
        };
        var occupied = Enumerable.Range(0, 16).Select(i =>
            WireBackend.SendAsync(client, users[i % 2], Managed, "seeded-relay")).ToArray();
        try
        {
            await barrier.FullAsync();
            await Skipped(workload);
            await Skipped(unapproved);
            if (relay)
                await Skipped(approved);
            await Call(client, approved, pending, 2, expected: HttpStatusCode.TooManyRequests);
            await WireBackend.SendAsync(client, approved, credential: "seeded-relay", expected: HttpStatusCode.TooManyRequests);
            Assert.True(health.IsDegraded(definition));
            Assert.Equal(16, target.Calls.Count());
        }
        finally
        {
            barrier.Release();
        }
        Assert.All(await Task.WhenAll(occupied), result => Assert.NotNull(result["result"]));
        Assert.NotNull((await Call(client, approved, pending, 2))["result"]);
        Assert.NotNull((await Call(client, approved, pending, 3))["error"]);
        Assert.Equal(17, target.Calls.Count());
    }
}

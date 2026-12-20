using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(0, 16)]
    [InlineData(16, 4)]
    public async Task AdmissionBoundsBlockedGrantChecksAndPreservesReferenceCapacity(int stalledCalls, int checks)
    {
        var identities = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var users = new List<string>();
        foreach (var identity in identities)
        {
            provider.UserId = identity;
            users.Add(await Redeem(first, await Code()));
        }
        BackendGraph();
        AddFixedBackend();
        await using var target = new WireBackend { Reply = AskOnce };
        await target.StartAsync();
        await using var portal = await StartAsync(graph, provider);
        target.Attach(portal);
        target.Attach(portal, "issues");
        using var client = Http(portal);
        foreach (var identity in identities)
        {
            provider.UserId = identity;
            await Replace(SearchGrant(portal));
        }
        var independent = users.Last();
        var direct = provider.AccessToken!;
        var grant = await SearchGrant(portal).ReadAsync(Ct);
        Assert.True(await SearchGrant(portal, null).ApproveAsync(grant!.Generation, Ct));
        var workload = await WorkloadAsync();
        var pending = (await Call(client, independent))["result"];
        Assert.NotNull(pending?["requestState"]);
        target.Reply = null;
        target.Messages.Clear();

        var barrier = new Barrier(stalledCalls);
        target.Intercept = async (message, http, _) =>
        {
            if (message.Method == "tools/call" && message.Host != "issues.example.org")
                await barrier.EnterAsync(http.RequestAborted);
            return false;
        };
        // Four principals can use all 32 reference slots without hitting their own limits.
        string Bearer(int index) => users[index / 8];
        var occupied = Enumerable.Range(0, stalledCalls).Select(i =>
            WireBackend.SendAsync(client, Bearer(i), Managed)).ToArray();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<JsonNode>[] waiting;
        try
        {
            if (stalledCalls > 0)
                await barrier.FullAsync();
            var before = target.Messages.Count;
            await using var transaction = await db.BeginTransactionAsync(Ct);
            await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
            waiting = Enumerable.Range(stalledCalls, checks).Select(i =>
                WireBackend.SendAsync(client, Bearer(i), Managed, ct: i == stalledCalls ? cancelled.Token : Ct,
                    expected: stalledCalls == 0 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests)).ToArray();
            await WaitForGrantLocksAsync(checks);

            var start = stalledCalls + checks;
            var excess = Enumerable.Range(start, 32 - start).Select(i =>
                WireBackend.SendAsync(client, Bearer(i), Managed, expected: HttpStatusCode.TooManyRequests));
            await Task.WhenAll(excess).WaitAsync(TimeSpan.FromSeconds(2), Ct);
            await Call(client, independent, pending, 2, expected: HttpStatusCode.TooManyRequests);
            await WireBackend.SendAsync(client, direct, Managed, expected: HttpStatusCode.TooManyRequests);
            var skipped = await WireBackend.SendAsync(client, workload, Managed);
            Assert.Equal("Tool unavailable.", skipped["error"]!["message"]!.ToString());
            Assert.Equal(before, target.Messages.Count);
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", Ct));
            Assert.NotNull((await WireBackend.SendAsync(client, independent, discover: true))["result"]);
            Assert.NotNull((await WireBackend.SendAsync(client, independent, Fixed))["result"]);
            var list = await WireBackend.SendAsync(client, independent);
            Assert.Equal(Fixed, Assert.Single(list["result"]!["tools"]!.AsArray())!["name"]!.ToString());
            Assert.All(target.Messages.Skip(before), m => Assert.Equal("issues.example.org", m.Host));

            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting[0]);
            await WaitForGrantLocksAsync(checks - 1);
            await transaction.RollbackAsync(Ct);
        }
        finally
        {
            barrier.Release();
        }
        Assert.All(await Task.WhenAll(occupied), result => Assert.NotNull(result["result"]));
        var completed = await Task.WhenAll(waiting.Skip(1));
        if (stalledCalls == 0)
            Assert.All(completed, result => Assert.NotNull(result["result"]));
        Assert.NotNull((await Call(client, independent, pending, 2))["result"]);
        Assert.NotNull((await Call(client, independent, pending, 3))["error"]);
        Assert.Equal(stalledCalls == 0 ? checks : stalledCalls + 1,
            target.Calls.Count(m => m.Host != "issues.example.org"));
    }

    private async Task WaitForGrantLocksAsync(int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        while (true)
        {
            // PostgreSQL otherwise reuses the first statistics snapshot inside the transaction.
            await Sql("SELECT pg_stat_clear_snapshot()");
            if ((long)(await Sql("""
                SELECT count(*) FROM pg_stat_activity
                WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock'
                """))! == count)
                return;
            await Task.Delay(10, timeout.Token);
        }
    }
}

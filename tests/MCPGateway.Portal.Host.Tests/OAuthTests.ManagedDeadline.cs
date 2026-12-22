using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData("initial", 0)]
    [InlineData("state", 1)]
    [InlineData("form", 1)]
    public async Task BackendOAuthChargesGrantSelectionAgainstDiscoveryAndContinuationBudget(string round, int allowedCalls)
    {
        var token = await Redeem(first, await Code());
        BackendGraph();
        graph.Edit("backends/search", b => b["limits"]!["operationTimeout"] = "3s");
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        var delayed = false;
        await using var target = new WireBackend
        {
            Intercept = async (m, _, calls) =>
            {
                if (m.Method == "tools/list" && calls == allowedCalls)
                {
                    delayed = true;
                    await Task.Delay(1800, Ct);
                }
                return false;
            },
            Reply = (m, calls) => m.Method != "tools/call" || calls != 1 ? null : round switch
            {
                "state" => """{"resultType":"input_required","requestState":"seeded-next"}""",
                "form" => Prompt(1, "seeded-state"),
                _ => null
            }
        };
        await target.StartAsync();
        target.Attach(left);
        target.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        await Replace(SearchGrant(left));

        // Wait for selection itself to block. Both delays individually fit the configured
        // timeout. Restoring a fresh budget after lookup would permit an extra tool POST.
        await using var tx = await db.BeginTransactionAsync(Ct);
        await Sql("LOCK TABLE backend_auth.named_grants IN ACCESS EXCLUSIVE MODE");
        var initial = Call(a, token);
        const string waiting = """
            SELECT EXISTS (SELECT FROM pg_locks WHERE relation = 'backend_auth.named_grants'::regclass
                AND mode = 'RowShareLock' AND NOT granted)
            """;
        for (var i = 0; i < 80 && await Sql(waiting) is false; i++)
            await Task.Delay(10, Ct);
        Assert.Equal(true, await Sql(waiting));
        await Task.Delay(1800, Ct);
        await tx.RollbackAsync(Ct);
        var response = await initial;
        if (round == "form")
        {
            Assert.NotNull(response["result"]);
            response = await Call(b, token, response["result"], 2);
        }
        Assert.True(delayed);
        Assert.Equal(allowedCalls, target.Calls.Count());
        Assert.Equal("Backend operation failed.", (string?)response["error"]!["message"]);
    }
}

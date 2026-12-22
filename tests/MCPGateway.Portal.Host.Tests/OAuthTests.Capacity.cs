using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MCPGateway.Grants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const int PoolSize = 8;
    private const string Fixed = "issue__search";
    private const string Managed = "find__search";

    private void AddFixedBackend()
    {
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = ExampleGraph.Mappings("issues", "search"));
        graph.UseIssueHeaders();
        graph.Edit("backends/issues", f => f["tools"]!["allow"] = new JsonArray("search"));
    }

    // Distinct pool keys model two processes while the test can still observe both EF pipelines.
    private async Task<string[]> StartReplicas(RefreshPair pair, string collector = "")
    {
        await one.StopAsync(Ct);
        await two.StopAsync(Ct);
        string[] pools = new string[2];
        var path = Path.Combine(graph.Secrets, "oauth_database");
        var settings = new NpgsqlConnectionStringBuilder(File.ReadAllText(path)) { MaxPoolSize = PoolSize };
        await pair.StartAsync(collector, timeout: 5, configure: index =>
        {
            AddFixedBackend();
            settings.ApplicationName = "replica" + index;
            pools[index - 1] = settings.ConnectionString;
            File.WriteAllText(path, settings.ConnectionString);
        });
        foreach (var app in new[] { pair.Left, pair.Right })
            pair.Target.Attach(app, "issues");
        Assert.True(await SearchGrant(pair.Left, null).ApproveAsync(pair.Original.Generation, Ct));
        return pools;
    }

    private static void ClearPools(IEnumerable<string> pools)
    {
        foreach (var pool in pools)
        {
            using var connection = new NpgsqlConnection(pool);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    private ReplicaBalancer Balance(RefreshPair pair) =>
        new(Path.Combine(graph.Secrets, "oauth_signing.pfx"), pair.A, pair.B);

    private static async Task Direct(HttpClient client, bool call)
    {
        var method = call ? "tools/call" : "tools/list";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Add("Authorization", "Bearer seeded-credential");
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Method", method);
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        var args = new JsonObject
        {
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
            }
        };
        if (call)
        {
            request.Headers.Add("MCP-Name", "search");
            request.Headers.Add("Mcp-Param-Site", "north");
            args["name"] = "search";
            args["arguments"] = new JsonObject { ["site"] = "north", ["q"] = "seeded-query" };
        }
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", method, id = 13, @params = args });
        using var response = await client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["result"];
        Assert.NotNull(result?[call ? "content" : "tools"]);
    }

    private async Task Backlog(bool grants = true, bool oauth = true)
    {
        if (grants)
            await Sql("""
                INSERT INTO backend_auth.continuations ("Id", "ExpiresAt", "Payload")
                SELECT 'expired-' || n, now() - interval '1 second', 'x' FROM generate_series(1,450) n
                """);
        if (oauth)
            await Sql("""
                INSERT INTO "Interactions" ("Id","Payload","ExpiresAt")
                SELECT 'expired-' || n, 'x', now() - interval '1 second' FROM generate_series(1,450) n;
                INSERT INTO "OpenIddictTokens" ("Id","Status","CreationDate","ExpirationDate")
                SELECT 'expired-' || n, 'revoked', now() - interval '14 days 1 second', now() - interval '1 second'
                FROM generate_series(1,450) n
                """);
    }

    private async Task<(long Grants, long Interactions, long Tokens)> RemainingAsync() => (
        (long)(await Sql("""SELECT count(*) FROM backend_auth.continuations WHERE "Id" LIKE 'expired-%' """))!,
        (long)(await Sql("""SELECT count(*) FROM "Interactions" WHERE "Id" LIKE 'expired-%' """))!,
        (long)(await Sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Id" LIKE 'expired-%' """))!);

    private static readonly CapacitySweeps.Counts Successful = new(1, 1, 0, 0);

    private async Task CheckFailedSweepAsync(CapacitySweeps sweeps)
    {
        // Each store can report Unavailable without throwing to the worker.
        // Leave the other accessible and prove neither pass receives full credit.
        var failed = new CapacitySweeps.Counts(1, 0, 1, 0);
        await Sql("ALTER TABLE backend_auth.continuations RENAME TO inaccessible");
        Assert.Equal((failed, Successful), await sweeps.RunAsync("grant fault", 1, 0, Ct));
        await Sql("ALTER TABLE backend_auth.inaccessible RENAME TO continuations");
        await Sql("""ALTER TABLE "OpenIddictTokens" RENAME TO inaccessible""");
        Assert.Equal((Successful, failed), await sweeps.RunAsync("OAuth fault", 0, 1, Ct));
        await Sql("""ALTER TABLE inaccessible RENAME TO "OpenIddictTokens" """);
        Assert.Equal((Successful, Successful), await sweeps.RunAsync("fault recovery", 1, 0, Ct));
    }

    private async Task InterruptSweep(CapacitySweeps sweeps)
    {
        // Interrupt the first OAuth batch after the grant batch commits. The
        // next replica must finish both stores while callers use the same pools.
        await using var tx = await db.BeginTransactionAsync(Ct);
        await Sql("""LOCK TABLE "Interactions" IN ACCESS EXCLUSIVE MODE""");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = sweeps.RunAsync("interruption", 1, 0, stop.Token);
        await WaitForGrantLocksAsync(1);
        await stop.CancelAsync();
        Assert.Equal((Successful, new CapacitySweeps.Counts(1, 0, 0, 1)), await pending);
        await tx.RollbackAsync(Ct);
        Assert.Equal((350L, 450L, 450L), await RemainingAsync());
    }

    [Fact]
    public async Task ReplicaCapacityMatrix()
    {
        // Observe before startup. The publication guard reuses an EF context
        // whose diagnostics can otherwise remain disabled for the first phases.
        using var stats = new CapacityMeasurements(db);
        stats.Start();
        await using var pair = new RefreshPair(this);
        var pools = await StartReplicas(pair);
        try
        {
            var workload = await WorkloadAsync();
            var direct = provider.AccessToken!;
            var owner = provider.UserId;
            provider.UserId = Guid.NewGuid().ToString();
            var secondWorkload = await WorkloadAsync();
            provider.UserId = owner;
            using var peer = pair.Target.Direct();
            await using var balance = Balance(pair);
            using var client = await balance.StartAsync();
            var process = await database.Resources(Ct);

            async Task Invoke(string token, string? name = null)
            {
                var response = await WireBackend.SendAsync(client, token, name);
                Assert.NotNull(response["result"]);
                if (name == null)
                    Assert.Equal(token == workload ? 1 : 2, response["result"]!["tools"]!.AsArray().Count);
            }

            var sweepers = new[] { pair.Left, pair.Right }.Select(app =>
                app.Services.GetServices<IHostedService>().OfType<GrantCleanup>().Single()).ToArray();
            // Prevent the hosted schedules from racing the accelerated passes.
            await Task.WhenAll(sweepers.Select(worker => worker.StopAsync(Ct)));
            Assert.All(sweepers, worker => Assert.True(worker.ExecuteTask!.IsCompleted));
            using var sweeps = new CapacitySweeps(sweepers);
            stats.Sweeps = sweeps;
            await stats.Measure("cold list", 2, 2, _ => Invoke(workload));
            await stats.Measure("direct list", 100, 8, _ => Direct(peer, false));
            await stats.Measure("direct call", 100, 8, _ => Direct(peer, true));
            pair.Target.Messages.Clear();
            await stats.Measure("warm list", 100, 8, _ => Invoke(workload));
            Assert.Equal(100, pair.Target.Messages.Count(m => m.Method == "tools/list"));
            await stats.Measure("workload fixed", 100, 8, _ => Invoke(workload, Fixed));
            await stats.Measure("JWT fixed", 100, 8, _ => Invoke(direct, Fixed));
            await stats.Measure("reference fixed", 100, 8, _ => Invoke(pair.Reference, Fixed));
            Assert.True(stats.PublicationChecks >= 200);
            await stats.Measure("JWT grant", 100, 8, _ => Invoke(direct, Managed));
            // Isolate benchmark groups from the fixed-window burst test on fast machines.
            await Task.Delay(1200, Ct);
            await stats.Measure("reference grant", 100, 8, _ => Invoke(pair.Reference, Managed));
            await stats.Measure("reference list", 100, 8, _ => Invoke(pair.Reference));
            pair.Target.Messages.Clear();

            pair.Target.Reply = (m, _) => m.Method == "tools/call" && m.Body["params"]!["requestState"] == null
                ? """{"resultType":"input_required","requestState":"seeded-state"}""" : null;
            await stats.Measure("state only", 100, 8, _ => Invoke(direct, Managed));
            Assert.Equal(200, pair.Target.Calls.Count());
            pair.Target.Messages.Clear();
            await Task.Delay(1200, Ct);
            // PostgreSQL's clock advances during the preceding load groups. Start the
            // five-second continuation budget at actual dispatch time on slower runners.
            pair.Clock.Advance(Math.Max(0, (int)Math.Ceiling((DateTimeOffset.UtcNow - pair.Now).TotalSeconds)));
            pair.Target.Reply = (m, _) => m.Method == "tools/call" && m.Body["params"]!["requestState"] == null
                ? Prompt(1, "seeded-state") : null;
            await stats.Measure("form resume", 100, 6, async i =>
            {
                var step = (await Call(client, pair.Reference))["result"];
                Assert.NotNull(step?["inputRequests"]);
                Assert.NotNull((await Call(client, pair.Reference, step, id: i + 2))["result"]?["content"]);
            });
            Assert.Equal(200, pair.Target.Calls.Count());
            pair.Target.Reply = null;
            pair.Target.Messages.Clear();

            await CheckFailedSweepAsync(sweeps);
            var lag = new Stopwatch();
            async Task WithCleanup(string phase, int left = 3, int right = 3, int clients = 0)
            {
                async Task Passes()
                {
                    var (grants, oauth) = await sweeps.RunAsync(phase, left, right, Ct, mixed: clients > 0);
                    Assert.Equal(0, grants.Cancelled + oauth.Cancelled);
                }

                await stats.Measure(phase, clients == 0 ? 0 : 114, clients, clients == 0 ? null : Mixed, Passes);
                var remaining = await RemainingAsync();
                stats.Note($"{phase} after six passes, continuations/interactions/tokens {remaining}");
                // At most five further batches on one healthy replica can drain
                // even a completely untouched 450-row backlog. Keep these out
                // of both the initial throughput and the failure denominator.
                for (var pass = 1; pass <= 5 && remaining != (0L, 0L, 0L); pass++)
                {
                    var name = $"{phase} catch-up {pass}";
                    Assert.Equal((Successful, Successful), await sweeps.RunAsync(name, 0, 1, Ct));
                    remaining = await RemainingAsync();
                    stats.Note($"{name} remaining {remaining}");
                }
                Assert.Equal((0L, 0L, 0L), remaining);
                stats.Note($"{phase} drained within {1000 + lag.ElapsedMilliseconds} ms of seeded wall-clock expiry");
            }
            foreach (var phase in new[] { "grant cleanup", "OAuth cleanup", "both cleanup" })
            {
                lag.Restart();
                await Backlog(grants: phase != "OAuth cleanup", oauth: phase != "grant cleanup");
                await WithCleanup(phase);
            }

            async Task Mixed(int i)
            {
                await ((i % 5) switch
                {
                    0 => Invoke(secondWorkload, Fixed),
                    1 => Invoke(pair.Reference),
                    2 => Invoke(pair.Reference, Managed),
                    3 => Invoke(direct, Managed),
                    _ => Invoke(workload)
                });
            }

            // Keep the comparison below one caller's limit even if the
            // faster fixed calls leave the slower references on a single host.
            await stats.Measure("mixed baseline", 114, 8, Mixed);
            lag.Restart();
            await Backlog();
            await InterruptSweep(sweeps);
            stats.Note($"cancelled and confirmed partial progress after {lag.ElapsedMilliseconds} ms including setup");
            await WithCleanup("mixed recovery", 0, 6, 8);

            pair.Target.Messages.Clear();
            pair.Provider.Refresh = async ct =>
            {
                await Task.Delay(100, ct);
                return Refreshed();
            };
            pair.Clock.Advance(61);
            await stats.Measure("JWT rotation", 12, 12, _ => Invoke(direct, Managed));
            Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
            Assert.All(pair.Target.Calls, message => Assert.Equal("Bearer " + NextBearer, message.Headers["Authorization"]));

            pair.Clock.Advance(61);
            lag.Restart();
            await Backlog();
            await WithCleanup("mixed rotation", clients: 10);
            Assert.Equal([FirstRefresh, Rotated], pair.Provider.Submitted.ToArray());

            await Task.Delay(1200, Ct);
            foreach (var concurrency in new[] { 1, 4, 8, 12 })
                await stats.Measure($"step {concurrency}", 48, concurrency, _ => Invoke(pair.Reference, Managed));
            var final = await database.Resources(Ct);
            stats.Note($"PostgreSQL cgroup CPU us {final.Micros - process.Micros}, memory bytes {process.Memory} to {final.Memory}");
            stats.Note($"round robin requests {balance.Requests}, backend bytes {pair.Target.ResponseBytes}");
        }
        finally
        {
            ClearPools(pools);
        }
    }
}

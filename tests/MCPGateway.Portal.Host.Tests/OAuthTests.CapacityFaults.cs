using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task ReplicaCapacityRecovery()
    {
        await using var receiver = new OtlpReceiver(stall: true);
        await receiver.StartAsync();
        var report = new List<string>();
        var timer = Stopwatch.StartNew();
        void Mark(string name) => report.Add($"{name}\t{timer.ElapsedMilliseconds}");
        await using var pair = new RefreshPair(this);
        var pools = await StartReplicas(pair, receiver.Endpoint);
        var peers = new[] { pair.A, pair.B };
        var workload = await WorkloadAsync();
        var direct = provider.AccessToken!;
        try
        {
            await using var balance = Balance(pair);
            using var client = await balance.StartAsync();
            async Task Success(string token, string backend)
            {
                var response = await WireBackend.SendAsync(client, token, backend);
                Assert.NotNull(response["result"]?["content"]);
            }

            async Task Probes(bool ready)
            {
                await Task.WhenAll(peers.Select(async peer =>
                {
                    Assert.Equal("MCPGateway live", await peer.GetStringAsync("/health/live", Ct));
                    using var response = await peer.GetAsync("/health/ready", Ct);
                    Assert.Equal(ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
                }));
            }

            async Task Restored(string name)
            {
                timer.Restart();
                // Old idle sockets can still fail after the primary returns. Probe both
                // pools before reopening, without retrying an application request.
                var failures = 0;
                foreach (var peer in peers)
                {
                    for (var i = 0; ; i++)
                    {
                        using var response = await peer.GetAsync("/health/ready", Ct);
                        if (response.IsSuccessStatusCode)
                            break;
                        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                        Assert.True(i < PoolSize);
                        failures++;
                    }
                }
                Mark($"{name} ready after {failures} failed probes");
                await Success(pair.Reference, Managed);
                await Success(pair.Reference, Managed);
                Mark($"{name} first two calls complete");
            }

            async Task RejectReference()
            {
                await Task.WhenAll(peers.Select(_ =>
                    WireBackend.SendAsync(client, pair.Reference, Managed, expected: HttpStatusCode.ServiceUnavailable)));
                Mark("two reference 503s");
            }

            await receiver.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
            timer.Restart();
            await Probes(true);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Success(pair.Reference, Managed)));
            Mark("collector down, probes and eight calls");
            timer.Restart();
            receiver.Release.SetResult();
            using (var resumed = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                resumed.CancelAfter(TimeSpan.FromSeconds(12));
                while (!receiver.Records("metrics").Any(row => OtlpReceiver.Text(row, 1) == "portal.telemetry.dropped"))
                    await Task.Delay(50, resumed.Token);
            }
            Mark("collector drop counter delivered");

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pair.Target.Intercept = async (message, http, _) =>
            {
                if (message.Method == "tools/call" && message.Host == "issues.example.org")
                    await release.Task.WaitAsync(http.RequestAborted);
                return false;
            };
            pair.Target.Messages.Clear();
            timer.Restart();
            var active = Enumerable.Range(0, 16).Select(_ => Success(workload, Fixed)).ToArray();
            try
            {
                using var arrived = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                arrived.CancelAfter(TimeSpan.FromSeconds(4));
                while (pair.Target.Calls.Count() != 16)
                    await Task.Delay(10, arrived.Token);
                await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
                    WireBackend.SendAsync(client, workload, Fixed, expected: HttpStatusCode.TooManyRequests)));
                await Success(pair.Reference, Managed);
                await Probes(true);
                Assert.Equal(17, pair.Target.Calls.Count());
                Mark("16 stalled, 32 refused, independent call and probes");
            }
            finally
            {
                release.SetResult();
            }
            timer.Restart();
            await Task.WhenAll(active);
            await Success(workload, Fixed);
            Mark("spike drained and next call");

            pair.Target.Intercept = null;
            pair.Target.Messages.Clear();
            pair.Target.Stall = true;
            timer.Restart();
            Assert.NotNull((await WireBackend.SendAsync(client, direct, Managed))["error"]);
            await pair.Target.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
            Assert.Single(pair.Target.Calls);
            Mark("downstream hang cancelled after one dispatch");
            timer.Restart();
            pair.Target.Stall = false;
            await Success(direct, Managed);
            Mark("next managed call");
            pair.Target.Messages.Clear();
            await using (var locked = await db.BeginTransactionAsync(Ct))
            {
                await Sql("SELECT 1 FROM backend_auth.named_grants FOR UPDATE");
                timer.Restart();
                var blocked = WireBackend.SendAsync(client, pair.Reference, Managed);
                await WaitForGrantLocksAsync(1);
                await Success(pair.Reference, Fixed);
                await Probes(true);
                Mark("independent reference and probes during grant wait");
                Assert.NotNull((await blocked.WaitAsync(TimeSpan.FromSeconds(8), Ct))["error"]);
                Assert.Equal("issues.example.org", Assert.Single(pair.Target.Calls).Host);
                Mark("grant wait bounded without dispatch");
                await locked.RollbackAsync(Ct);
            }
            await Restored("grant lock");
            pair.Target.Messages.Clear();
            await Sql("""ALTER TABLE "OpenIddictTokens" RENAME TO inaccessible""");
            timer.Restart();
            await RejectReference();
            Assert.Empty(pair.Target.Messages);
            await Probes(false);
            await Success(direct, Managed);
            await Sql("""ALTER TABLE inaccessible RENAME TO "OpenIddictTokens" """);
            await Restored("reference table");

            await Sql("ALTER TABLE backend_auth.named_grants RENAME TO inaccessible");
            pair.Target.Messages.Clear();
            timer.Restart();
            foreach (var token in new[] { direct, pair.Reference })
                Assert.NotNull((await WireBackend.SendAsync(client, token, Managed))["error"]);
            Mark("two grant errors");
            Assert.Empty(pair.Target.Messages);
            await Probes(false);
            await Success(pair.Reference, Fixed);
            await Sql("ALTER TABLE backend_auth.inaccessible RENAME TO named_grants");
            await Restored("grant table");

            var held = new List<NpgsqlConnection>();
            try
            {
                foreach (var key in pools)
                    for (var i = 0; i < PoolSize; i++)
                    {
                        var connection = new NpgsqlConnection(key);
                        held.Add(connection);
                        await connection.OpenAsync(Ct);
                    }
                timer.Restart();
                var refused = RejectReference();
                await Success(workload, Fixed);
                Mark("direct call during pool exhaustion");
                await Probes(false);
                Mark("pool exhaustion probes");
                await refused;
            }
            finally
            {
                foreach (var connection in held)
                    await connection.DisposeAsync();
            }
            await Restored("pool");

            await DisableDatabaseAsync();
            timer.Restart();
            await RejectReference();
            await Probes(false);
            await Success(workload, Fixed);
            Assert.NotNull((await WireBackend.SendAsync(client, direct, Managed))["error"]);
            Mark("primary outage checks");
            await database.AllowConnectionsAsync(db.Database, true, Ct);
            await Restored("primary");

            var grant = pair.Grant;
            var state = await grant.BeginAsync("owner", "seeded-verifier", Ct);
            Assert.NotNull(await grant.TakeAsync("owner", state!, Ct));
            Assert.True(await grant.RemoveAsync(pair.Original.Generation, Ct));
            using var revoked = await Revoke(pair.A, pair.Reference);
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
            await pair.Left.StopAsync(Ct);
            await pair.Right.StopAsync(Ct);
            graph.Edit("backends/issues", f => f["settings"]!["deny"] = new JsonArray("search"));
            pair.Target.Messages.Clear();
            timer.Restart();
            foreach (var key in pools)
            {
                File.WriteAllText(Path.Combine(graph.Secrets, "oauth_database"), key);
                await using var host = await StartAsync(graph, provider);
                pair.Target.Attach(host, "issues");
                pair.Target.Attach(host);
                using var http = Http(host);
                Assert.Equal("MCPGateway ready", await http.GetStringAsync("/health/ready", Ct));
                await WireBackend.SendAsync(http, pair.Reference, Fixed, expected: HttpStatusCode.Unauthorized);
                Assert.NotNull((await WireBackend.SendAsync(http, workload, Fixed))["error"]);
                Assert.NotNull((await WireBackend.SendAsync(http, direct, Managed))["error"]);
                Assert.Null(await SearchGrant(host).TakeAsync("owner", state!, Ct));
                Assert.Null(await SearchGrant(host).ReadAsync(Ct));
            }
            Mark("two cold starts and policy cutover checks");
            Assert.Empty(pair.Target.Messages);
            foreach (var seed in new[] { "seeded-", workload, direct, pair.Reference, state!, Tenant, provider.UserId, db.Database })
                Assert.DoesNotContain(seed, receiver.Raw);
            CapacityMeasurements.Save("recovery", report);
        }
        finally
        {
            ClearPools(pools);
        }
    }
}

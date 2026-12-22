using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Backends;
using MCPGateway.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using MCPGateway.Grants;
using MCPGateway.Observability;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private static async Task<Dictionary<string, long>> PublishAsync(ExampleGraph graph)
    {
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        var apply = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, preview.Receipt, Ct);
        graph.Published = config.Fingerprint;
        return apply.Counts;
    }

    [Fact]
    public async Task CleanupIdleRetentionPreservesLiveFamiliesAndDrainsBoundedBatchesAcrossReplicas()
    {
        await one.StopAsync(Ct);
        await two.StopAsync(Ct);
        await Sql("""
            INSERT INTO "OpenIddictApplications" ("Id","ClientId") VALUES ('app','seeded-removed');
            INSERT INTO "OpenIddictAuthorizations" ("Id","CreationDate","ApplicationId","Status")
            VALUES ('family',now(),'app','valid');
            INSERT INTO "OpenIddictTokens" ("Id","AuthorizationId","ApplicationId","Status","CreationDate","ExpirationDate")
            VALUES ('redeemed','family','app','redeemed',now(),now()+interval '1 minute'),
                   ('live','family','app','valid',now(),now()+interval '15 days');
            INSERT INTO "OpenIddictTokens" ("Id","Status","CreationDate","ExpirationDate")
            SELECT i::text,'revoked',now(),now()+interval '20 days' FROM generate_series(1,205) i;
            INSERT INTO "Interactions" ("Id","Payload","ExpiresAt")
            SELECT i::text,'seeded-pending',now()+interval '1 minute' FROM generate_series(1,205) i;
            INSERT INTO backend_auth.registrations ("Id","Claim","Started") VALUES ('claim',gen_random_uuid(),now());
            """);
        var clock = new RefreshClock();
        using var telemetry = new PortalTelemetry(null);
        var options = GrantDatabase.Options(File.ReadAllText(Path.Combine(graph.Secrets, "oauth_database")));
        GrantCleanup Worker() => new(options, clock, telemetry, graph: graph.Load());
        using var a = Worker();
        using var b = Worker();
        const string tokens = """SELECT count(*) FROM "OpenIddictTokens" """;
        const string interactions = """SELECT count(*) FROM "Interactions" """;
        clock.Advance(13 * 86400);
        Assert.True(await a.SweepAsync(Ct));
        Assert.Equal(105L, await Sql(interactions));
        Assert.Equal(207L, await Sql(tokens));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.registrations"));
        clock.Advance(86460);
        await Task.WhenAll(a.SweepAsync(Ct), b.SweepAsync(Ct));
        Assert.Equal(0L, await Sql(interactions));
        Assert.Equal(7L, await Sql(tokens));
        Assert.False(await a.SweepAsync(Ct));
        Assert.Equal(2L, await Sql(tokens));
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" """));
        clock.Advance(86400);
        Assert.False(await b.SweepAsync(Ct));
        Assert.Equal(0L, await Sql(tokens));
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" """));
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictApplications" WHERE "Id" = 'app' """));
        Assert.Equal((long)graph.Load().ClientIds.Length, await Sql("""SELECT count(*) FROM "OpenIddictApplications" """));
        Assert.True((long)(await Sql("""SELECT count(*) FROM "DataProtectionKeys" """))! > 0);
        Assert.Equal(3L, await Sql("""
            SELECT count(*) FROM pg_indexes WHERE indexname IN ('token_retention','authorization_retention','token_expiration')
            """));
    }

    [Fact]
    public async Task ProxyModesRequirePublicationEvenBeforeAddingProviderGrants()
    {
        await one.StopAsync(Ct);
        await two.StopAsync(Ct);
        foreach (var mode in new[] { "none", "all", "exact", "all", "none" })
        {
            graph.OmitProxies = mode == "all";
            graph.Proxies = mode == "exact" ? ["127.0.0.1", "192.0.2.1"] : [];
            await using (var stale = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]))
                await Assert.ThrowsAsync<InvalidOperationException>(() => stale.StartAsync(Ct));
            await PublishAsync(graph);
            var published = await Sql("SELECT generation FROM backend_auth.deployment");
            Array.Reverse(graph.Proxies);
            Assert.Equal(graph.Published, graph.Load().Fingerprint);
            await using var ready = await StartAsync(graph, provider);
            Assert.Equal(published, await Sql("SELECT generation FROM backend_auth.deployment"));
            using var http = Http(ready);
            using var meta = await http.GetAsync("/.well-known/oauth-authorization-server", Ct);
            Assert.Equal(mode == "none" ? HttpStatusCode.BadRequest : HttpStatusCode.OK, meta.StatusCode);
        }
    }

    [Fact]
    public async Task CleanupUnrelatedSettingNeedsNoPublicationOrDrain()
    {
        var generation = await Sql("SELECT generation FROM backend_auth.deployment");
        graph.Pruning = "1s";
        await using var replica = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]);
        await replica.StartAsync(Ct);
        Assert.Equal(generation, await Sql("SELECT generation FROM backend_auth.deployment"));
        Assert.Equal(TimeSpan.FromSeconds(1), replica.Services.GetRequiredService<Configuration.PortalConfiguration>().OpenIddictRetention);
    }

    [Fact]
    public async Task CleanupBothHostsRecoverTheirPublicationLocksBeforeServingAgain()
    {
        var config = graph.Load();
        Task Probe() => Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        var token = await Redeem(first, await Code());
        await Assert.ThrowsAsync<InvalidOperationException>(Probe);
        await DisableDatabaseAsync();
        await Both(token, HttpStatusCode.ServiceUnavailable);
        await Both(provider.AccessToken!, HttpStatusCode.OK);
        await database.AllowConnectionsAsync(db.Database, true, Ct);

        // A request can be the first indication of recovery, before readiness runs.
        await Both(token, HttpStatusCode.OK);
        await Assert.ThrowsAsync<InvalidOperationException>(Probe);

        // Lose just the two lease sessions. Readiness alone must restore both,
        // even with healthy pooled connections available for ordinary queries.
        Assert.Equal(2L, await Sql("""
            WITH leases AS MATERIALIZED (
                SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND mode = 'ShareLock'
                    AND database = (SELECT oid FROM pg_database WHERE datname=current_database())
                    AND objid = 112444 AND granted AND pid <> pg_backend_pid())
            SELECT sum(pg_terminate_backend(pid, 2000)::int) FROM leases
            """));
        foreach (var client in new[] { first, second })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", Ct)).StatusCode);
        await one.StopAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(Probe);
        await two.StopAsync(Ct);
        Assert.Equal(0L, (await PublishAsync(graph))["retiredTokens"]);
    }

    [Fact]
    public async Task CleanupDisconnectedReplicasRejectPendingAndSupersededDeployments()
    {
        var config = graph.Load();
        var token = await Redeem(first, await Code());
        await DisableDatabaseAsync();
        await database.AllowConnectionsAsync(db.Database, true, Ct);
        await Sql("""
            INSERT INTO backend_auth.continuations ("Id","Payload","ExpiresAt")
            VALUES ('new','seeded',now()-interval '1 minute')
            """);
        var plan = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        await using (var tx = await db.BeginTransactionAsync(Ct))
        {
            await Sql("""SELECT "Id" FROM backend_auth.continuations FOR UPDATE""");
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, plan.Receipt, Ct));
            await tx.RollbackAsync(Ct);
        }
        async Task Rejected()
        {
            await Both(token, HttpStatusCode.ServiceUnavailable);
            foreach (var client in new[] { first, second })
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready", Ct)).StatusCode);
        }
        await Rejected();
        await PublishAsync(graph);
        await Rejected();
        await using var current = await StartAsync(graph, provider);
        using var client = Http(current);
        await List(client, token, HttpStatusCode.OK);
    }

    [Fact]
    public async Task CleanupPublicationRequiresDrainMatchingPrimaryAndCompleteGraph()
    {
        var before = graph.Load();
        var reference = await Redeem(first, await Code());
        var code = await Code();
        var retained = await Redeem(first, await Code(Document), Document);
        var generation = await Sql("SELECT generation FROM backend_auth.deployment");
        graph.Edit("portals/cloudflare-mcp", p => p["clients"]!["registered"]!.AsArray().RemoveAt(0));
        var after = graph.Load();
        Task<(string Receipt, Dictionary<string, long> Counts)> Maintain(string? receipt = null) =>
            Program.MaintainDatabaseAsync(after, graph.Secrets, after.Fingerprint, receipt, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Maintain());
        Assert.Equal(0, await Program.Main(["--validate", .. graph.Arguments]));
        await using (var stale = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.StartAsync(Ct));
        await Both(reference, HttpStatusCode.OK);
        await Task.WhenAll(one.StopAsync(Ct), two.StopAsync(Ct));
        Assert.Equal(1, await Program.Main(["--cleanup-preview", before.Fingerprint, .. graph.Arguments]));
        Assert.Equal(0, await Program.Main(["--cleanup-preview", after.Fingerprint, .. graph.Arguments]));
        var preview = await Maintain();
        Assert.Equal(2L, preview.Counts["retiredSessions"]);
        Assert.Equal(2L, preview.Counts["retiredTokens"]);
        Assert.Equal(generation, await Sql("SELECT generation FROM backend_auth.deployment"));
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Status" = 'revoked' """));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Maintain(new string('F', 64)));
        var apply = await Maintain(preview.Receipt);
        Assert.Equal(preview.Counts, apply.Counts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Maintain(preview.Receipt));
        graph.Published = after.Fingerprint;
        await using (var app = await StartAsync(graph, provider))
        {
            using var client = Http(app);
            await List(client, reference, HttpStatusCode.Unauthorized);
            await List(client, retained, HttpStatusCode.OK);
        }

        graph.Edit("portals/cloudflare-mcp", p => p["clients"]!["registered"]!.AsArray().Insert(0, Client));
        await using var reattached = await StartAsync(graph, provider);
        using var http = Http(reattached);
        await List(http, retained, HttpStatusCode.OK);
        await List(http, reference, HttpStatusCode.Unauthorized);
        using var rejected = await http.PostAsync("/token", new FormUrlEncodedContent(Redemption(code, Client)), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task CleanupPreservesDirectApprovalWhenSameTextOAuthIdIsRetired()
    {
        BackendGraph();
        void Rename(string id) => graph.Edit("clients/cli", p => p["clientId"] = id);
        Rename(Proxy);
        await using (var app = await StartAsync(graph, provider))
        {
            var direct = SearchGrant(app, null);
            await Replace(direct);
            var active = await direct.ReadAsync(Ct);
            Assert.True(await SearchGrant(app, Proxy).ApproveAsync(active!.Generation, Ct));
        }
        Assert.Equal(0L, (await PublishAsync(graph))["removedPermissions"]);
        await using (var app = await StartAsync(graph, provider))
        {
            Assert.True((await SearchGrant(app, null).ReadAsync(Ct))!.Approved);
            Assert.True((await SearchGrant(app, Proxy).ReadAsync(Ct))!.Approved);
        }
        Rename(Client);
        Assert.Equal(1L, (await PublishAsync(graph))["removedPermissions"]);
        Rename(Proxy);
        await using var reattached = await StartAsync(graph, provider);
        Assert.True((await SearchGrant(reattached, null).ReadAsync(Ct))!.Approved);
        Assert.False((await SearchGrant(reattached, Proxy).ReadAsync(Ct))!.Approved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupScopePreservesSharedOwnersNamesAndClientsAcrossPortalCutovers(bool rename)
    {
        SharedBackends();
        graph.Edit("portals/west", p => p["backends"]!.AsArray().Add(JsonNode.Parse("""{"name":"search","connection":"archive"}""")));
        var user = SearchCaller();
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        IBackendGrant Open(WebApplication app, CallerContext caller, string portal = "west", string name = "default") =>
            app.Services.GetRequiredService<IGrantStore>().Open(portal, "search", portal == "west"
                ? caller with { EntraApplicationId = Guid.Parse(WestProxy), ApiAudience = Guid.Parse(WestApi) }
                : caller, name);

        async Task<GrantSnapshot> ConnectGrant(IBackendGrant slot)
        {
            var pending = await slot.BeginAsync("browser", "seeded-verifier", Ct);
            var login = await slot.TakeAsync("browser", pending!, Ct);
            Assert.True(await login!.CommitAsync(new BackendTokens("seeded-access", DateTimeOffset.UtcNow.AddMinutes(10),
                "seeded-refresh"), ["read"], "seeded-owner", Ct));
            return (await slot.ReadAsync(Ct))!;
        }

        GrantSnapshot live;
        GrantSnapshot archive;
        await using (var a = await StartAsync(graph, provider))
        await using (var b = await StartAsync(graph, provider))
        {
            live = await ConnectGrant(Open(a, user));
            await ConnectGrant(Open(b, other));
            archive = await ConnectGrant(Open(b, user, name: "archive"));
            var east = Open(a, user, "cloudflare-mcp");
            Assert.True(await east.ApproveAsync(live.Generation, Ct));
            Assert.True(await Open(a, user with { OAuthClientId = Document }).ApproveAsync(live.Generation, Ct));
            Assert.NotNull(await east.BeginAsync("browser", "seeded-verifier", Ct));
            Assert.NotNull(await Open(b, other).BeginAsync("browser", "seeded-verifier", Ct));
            Assert.NotNull(await east.TryLeaseAsync(live.Version, TimeSpan.FromMinutes(1), Ct));
        }
        var original = Path.Combine(graph.Root, "portals/cloudflare-mcp.json");
        File.Move(original, Path.Combine(graph.Root, "removed.json"));
        const string previous = "atlassian-mcp";
        var alternate = Path.Combine(graph.Root, "portals", previous + ".json");
        if (rename)
        {
            File.Copy(Path.Combine(graph.Root, "removed.json"), alternate);
            graph.Edit("portals/" + previous, p =>
            {
                p["hosts"] = new JsonArray("atlassian-mcp.mcpkoskino.test");
                p["origin"] = "https://atlassian-mcp.mcpkoskino.test";
            });
        }
        await using (var stale = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.StartAsync(Ct));
        Assert.Equal(3L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        var result = await PublishAsync(graph);
        Assert.Equal(1L, result["removedPermissions"]);
        Assert.Equal(1L, result["obsoleteLogins"]);
        Assert.Equal(0L, result["retiredGrants"]);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        if (rename)
        {
            await using var a = await StartAsync(graph, provider);
            await using var b = await StartAsync(graph, provider);
            var connection = Open(a, user, previous);
            Assert.False((await connection.ReadAsync(Ct))!.Approved);
            Assert.True((await Open(b, user).ReadAsync(Ct))!.Approved);
            Assert.True(await connection.ApproveAsync(live.Generation, Ct));
            Assert.True((await Open(b, user, previous).ReadAsync(Ct))!.Approved);
            File.Delete(alternate);
        }
        File.Move(Path.Combine(graph.Root, "removed.json"), original);
        await using (var restored = await StartAsync(graph, provider))
        {
            Assert.False((await Open(restored, user, "cloudflare-mcp").ReadAsync(Ct))!.Approved);
            Assert.True((await Open(restored, user).ReadAsync(Ct))!.Approved);
            Assert.False((await Open(restored, user).ReadAsync(Ct))!.RefreshPending);
            Assert.True((await Open(restored, user with { OAuthClientId = Document }).ReadAsync(Ct))!.Approved);
            Assert.True((await Open(restored, other).InspectAsync(Ct))!.LoginPending);
        }
        graph.Edit("portals/west", p => p["clients"]!["registered"]!.AsArray().RemoveAt(1));
        Assert.Equal(1L, (await PublishAsync(graph))["removedPermissions"]);
        graph.Edit("portals/west", p => p["backends"]!.AsArray().RemoveAt(0));
        MapSearch("[]");
        Assert.Equal(2L, (await PublishAsync(graph))["retiredGrants"]);
        MapSearch("""[{"name":"search"}]""");
        await using (var restored = await StartAsync(graph, provider))
        {
            Assert.Null(await Open(restored, user, "cloudflare-mcp").ReadAsync(Ct));
            Assert.Equal(archive.Generation, (await Open(restored, user, name: "archive").ReadAsync(Ct))!.Generation);
        }
        graph.Edit("portals/west", p => p["backends"] = new JsonArray());
        Assert.Equal(1L, (await PublishAsync(graph))["retiredGrants"]);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
        Assert.Equal(0, provider.Exchanges);
    }

    [Fact]
    public async Task CleanupInterruptionBlocksStartupAndResumesOnlyTheSameTarget()
    {
        await Task.WhenAll(one.StopAsync(Ct), two.StopAsync(Ct));
        await Sql("""
            INSERT INTO backend_auth.continuations ("Id","Payload","ExpiresAt")
            SELECT i::text,'seeded',now() - (206 - i) * interval '1 second' FROM generate_series(1,205) i;
            """);
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        Assert.Equal(205L, preview.Counts["continuations"]);
        await using (var tx = await db.BeginTransactionAsync(Ct))
        {
            await Sql("""SELECT "Id" FROM backend_auth.continuations WHERE "Id" = '205' FOR UPDATE""");
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, preview.Receipt, Ct));
            await tx.RollbackAsync(Ct);
        }
        Assert.Equal(true, await Sql("SELECT pending IS NOT NULL FROM backend_auth.deployment"));
        var remaining = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        Assert.Equal(5L, remaining.Counts["continuations"]);
        Assert.Equal(preview.Receipt, remaining.Receipt);
        await using (var app = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));
        EnableGrants();
        Assert.Equal(1, await Program.Main(["--cleanup-preview", graph.Load().Fingerprint, .. graph.Arguments]));
        await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, preview.Receipt, Ct);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.continuations"));
        Assert.Equal(true, await Sql("SELECT pending IS NULL FROM backend_auth.deployment"));
        await PublishAsync(graph);
        await using var restored = await StartAsync(graph, provider);
        using var http = Http(restored);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/ready", Ct)).StatusCode);
    }

    private Task<object?> RevertRetentionSchemaAsync() => Sql("""
            DROP TABLE backend_auth.deployment;
            ALTER TABLE backend_auth.named_grants DROP COLUMN "Revision";
            ALTER TABLE backend_auth.logins DROP COLUMN "Revision";
            ALTER TABLE backend_auth.continuations DROP COLUMN "Revision";
            DROP INDEX backend_auth."IX_registrations_Started";
            DELETE FROM backend_auth."__EFMigrationsHistory" WHERE "MigrationId" = '20261220123622_Retention';
            ALTER TABLE "Interactions" DROP COLUMN "Revision";
            DROP INDEX token_retention, token_expiration, authorization_retention;
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220123621_Retention';
            """);

    [Fact]
    public async Task CleanupAdoptsPopulatedNamedStoreAndRequiresProofForUnapprovedLegacyName()
    {
        BackendGraph();
        MapSearch("""[{"name":"search"},{"name":"search","connection":"archive"}]""");
        var config = graph.Load();
        var options = GrantDatabase.Options(File.ReadAllText(Path.Combine(graph.Secrets, "oauth_database")));
        await using var storage = new GrantDatabase(options);
        IMappingRevisions old;
        GrantSnapshot live;
        await using (var app = await StartAsync(graph, provider))
        {
            old = app.Services.GetRequiredService<IMappingRevisions>();
            var primary = SearchGrant(app);
            var alternate = app.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "search", SearchCaller(), "archive");
            await Replace(primary);
            await Replace(alternate);
            live = (await primary.ReadAsync(Ct))!;
            Assert.True(await alternate.WithdrawAsync((await alternate.ReadAsync(Ct))!.Generation, Ct));
        }
        foreach (var portal in config.Portals.Values.DistinctBy(p => p.Id))
            foreach (var backend in portal.Backends)
            {
                var oldKey = MappingRevisions.AssignmentKey(config, portal, backend, true);
                var revision = old.Assignment(portal.Id, backend.Id, backend.Connection);
                Assert.Equal(1, await storage.Database.ExecuteSqlAsync($"""
                    UPDATE backend_auth.named_mappings SET "Id" = {oldKey} WHERE "Revision" = {revision}
                    """, Ct));
            }
        await Sql("""DELETE FROM backend_auth.named_mappings WHERE "Id" LIKE '%:%' AND "Id" NOT LIKE 'portal:%' """);
        await RevertRetentionSchemaAsync();
        await using (var upgraded = await StartAsync(graph, provider))
        {
            Assert.Equal(old.Portal("cloudflare-mcp"), upgraded.Services.GetRequiredService<IMappingRevisions>().Portal("cloudflare-mcp"));
            Assert.Equal(2L, await Sql("""SELECT count(*) FROM backend_auth.named_grants WHERE "Revision" IS NULL"""));
        }
        EnableForms();
        var changed = graph.Load();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.MaintainDatabaseAsync(changed, graph.Secrets, changed.Fingerprint, null, Ct));
        MapSearch("""[{"name":"search"},{"name":"search","connection":"archive"}]""");
        await using (var original = await StartAsync(graph, provider))
        {
            var alternate = original.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "search", SearchCaller(), "archive");
            Assert.False((await alternate.ReadAsync(Ct))!.Approved);
        }
        EnableForms();
        Assert.Equal(1L, (await PublishAsync(graph))["retiredGrants"]);
        await using var updated = await StartAsync(graph, provider);
        var retained = (await SearchGrant(updated).ReadAsync(Ct))!;
        Assert.Equal(live.Generation, retained.Generation);
        Assert.True(retained.Approved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupFencesDelayedDiscoveryAndRegistrationAfterEndpointChange(bool metadata)
    {
        BackendGraph();
        await using var app = await StartAsync(graph, provider);
        using var remote = new IndependentProvider();
        remote.Attach(app);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Hold(CancellationToken ct)
        {
            waiting.SetResult();
            return release.Task.WaitAsync(ct);
        }
        if (metadata)
            remote.OnMetadata = Hold;
        else
            remote.OnRegistration = Hold;
        var portal = graph.Load().Portals[Host];
        var discovery = app.Services.GetRequiredService<BackendOAuth>().DiscoverAsync(portal, portal.Backends.Single(), Ct);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
            await app.StopAsync(Ct);
            graph.Edit("backends/search", b => b["endpoint"] = "https://new.example.org/mcp");
            var publication = await PublishAsync(graph);
            Assert.Equal(metadata ? 0L : 1L, publication["obsoleteRegistrations"]);
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAsync<GrantStoreException>(() => discovery);
        Assert.Equal(metadata ? 0 : 1, remote.Registrations);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.registrations"));
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        Assert.Equal(0L, preview.Counts["obsoleteRegistrations"]);
    }

    [Fact]
    public async Task CleanupFencesCompletionEvenWhenTheRegistrationSlotSurvives()
    {
        BackendGraph();
        await using var old = await StartAsync(graph, provider);
        var portal = graph.Load().Portals[Host];
        var key = Configuration.BackendReturn.Key(portal, portal.Backends.Single());
        var previous = old.Services.GetRequiredService<IBackendRegistrationStore>();
        var attempts = 0;
        var pending = previous.GetOrRegisterAsync(key, "binding", null, async ct =>
        {
            attempts++;
            await old.StopAsync(ct);
            Assert.Equal(0L, (await PublishAsync(graph))["obsoleteRegistrations"]);
            return "seeded-delayed";
        }, Ct);
        await Assert.ThrowsAsync<GrantStoreException>(() => pending);
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM backend_auth.registrations WHERE "Payload" IS NULL"""));
        await Sql("""UPDATE backend_auth.registrations SET "Started" = now() - interval '65 seconds' """);
        await using var current = await StartAsync(graph, provider);
        var storage = current.Services.GetRequiredService<IBackendRegistrationStore>();
        Task<string> Register(CancellationToken _) => Task.FromResult("seeded-new-" + ++attempts);
        var replacement = await storage.GetOrRegisterAsync(key, "binding", null, Register, Ct);
        Assert.Equal("seeded-new-2", replacement.ClientId);
        await Assert.ThrowsAsync<GrantStoreException>(() =>
            previous.GetOrRegisterAsync(key, "other", replacement.Generation, Register, Ct));
        Assert.Equal(replacement, await storage.GetOrRegisterAsync(key, "binding", null, Register, Ct));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CleanupKeepsCompatibleRegistrationUntilTheBackendDefinitionDisappears()
    {
        BackendGraph();
        var file = Path.Combine(graph.Root, "backends/search.json");
        var graphBefore = graph.Load();
        var portal = graphBefore.Portals[Host];
        var key = Configuration.BackendReturn.Key(portal, portal.Backends.Single());
        var calls = 0;
        await using (var app = await StartAsync(graph, provider))
            await app.Services.GetRequiredService<IBackendRegistrationStore>().GetOrRegisterAsync(key, "binding", null,
                _ => Task.FromResult("seeded-" + ++calls), Ct);
        foreach (var id in new[] { "cloudflare-mcp", "east", "west" })
            graph.Edit("portals/" + id, p => p["backends"] = new JsonArray());
        Assert.Equal(0L, (await PublishAsync(graph))["obsoleteRegistrations"]);
        File.Move(file, Path.Combine(graph.Root, "removed.json"));
        Assert.Equal(1L, (await PublishAsync(graph))["obsoleteRegistrations"]);
        File.Move(Path.Combine(graph.Root, "removed.json"), file);
        EnableForms();
        await using var restored = await StartAsync(graph, provider);
        Assert.Null(await restored.Services.GetRequiredService<IBackendRegistrationStore>().ReadAsync(key, Ct));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CleanupPreviewProjectsOrphansAndStaleWorkersCannotDeleteNewState()
    {
        var old = (MappingRevisions)one.Services.GetRequiredService<IMappingRevisions>();
        var graphBefore = graph.Load();
        await Task.WhenAll(one.StopAsync(Ct), two.StopAsync(Ct));
        await Sql("""
            INSERT INTO "OpenIddictApplications" ("Id","ClientId") VALUES ('app','seeded-removed');
            INSERT INTO "OpenIddictAuthorizations" ("Id","CreationDate","ApplicationId","Status")
            VALUES ('family',now()-interval '2 hours','app','revoked');
            INSERT INTO "OpenIddictTokens" ("Id","AuthorizationId","ApplicationId","Status","CreationDate","ExpirationDate")
            VALUES ('retired','family','app','revoked',now()-interval '2 hours',now() + interval '1 hour');
            """);
        graph.Pruning = "1h";
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        foreach (var category in new[] { "tokens", "authorizations", "applications" })
            Assert.Equal(1L, preview.Counts[category]);
        var applied = await PublishAsync(graph);
        Assert.Equal(preview.Counts, applied);
        await Sql("""
            INSERT INTO backend_auth.continuations ("Id","Payload","ExpiresAt")
            VALUES ('new','seeded',now()-interval '1 minute');
            """);
        var options = GrantDatabase.Options(File.ReadAllText(Path.Combine(graph.Secrets, "oauth_database")));
        using var telemetry = new PortalTelemetry(null);
        using var stale = new GrantCleanup(options, TimeProvider.System, telemetry, revisions: old, graph: graphBefore);
        Assert.False(await stale.SweepAsync(Ct));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM backend_auth.continuations"));
        var next = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        Assert.Equal(0, await Program.Main(["--cleanup-apply", config.Fingerprint, next.Receipt, .. graph.Arguments]));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.continuations"));
    }
}

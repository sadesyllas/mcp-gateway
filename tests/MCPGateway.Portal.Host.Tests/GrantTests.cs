using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using MCPGateway.Observability;
using MCPGateway.Grants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class GrantTests(OAuthDatabase database) : IClassFixture<OAuthDatabase>, IAsyncLifetime
{
    private DbContextOptions<GrantDatabase> options = null!;
    private MappingRevisions revisions = null!;
    private GrantDatabase db = null!;
    private readonly ExampleGraph graph = new();
    private readonly Clock clock = new();
    private readonly IDataProtectionProvider ring = new EphemeralDataProtectionProvider();
    private readonly CallerContext user = new(new("public", false,
        Guid.Parse("11111111-1111-4111-8111-111111111111"), Guid.NewGuid()),
        Guid.Parse("55555555-5555-4555-8555-555555555555"), Guid.Parse("44444444-4444-4444-8444-444444444444"),
        null, DateTimeOffset.UtcNow.AddDays(2), ["mcp.access"], ["Engineer"], [Guid.Parse("22222222-2222-4222-8222-222222222222")]);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private CallerContext OtherClient => user with { OAuthClientId = "cli" };
    private DateTimeOffset Now => clock.GetUtcNow();

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan by) => now += by;
    }

    public async ValueTask InitializeAsync()
    {
        options = GrantDatabase.Options(await database.CreateAsync(Ct));
        db = new GrantDatabase(options);
        await db.Database.MigrateAsync(Ct);
        File.WriteAllText(Path.Combine(graph.Secrets, "proxy_secret"), "seeded-proxy");
        graph.Local();
        graph.Edit("policies/engineering", p => p["clientIds"]!.AsArray().Add("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
        var local = JsonNode.Parse(File.ReadAllText(Path.Combine(graph.Root, "local/portals/cloudflare-mcp.json")))!;
        graph.Edit("defaults", f => f["callbackOrigin"] = "https://auth.example.org");
        foreach (var portal in new[] { "east", "west" })
            graph.Edit("portals/" + portal, p =>
            {
                p["oauth"] = local["oauth"]!.DeepClone();
                p["entra"] = "local";
                p["clients"] = local["clients"]!.DeepClone();
                p["backends"] = portal == "east" ? ExampleGraph.Mappings("alpha", "beta") : ExampleGraph.Mappings("alpha");
            });
        foreach (var id in new[] { "alpha", "beta" })
        {
            File.Copy(Path.Combine(graph.Root, "backends/issues.json"), Path.Combine(graph.Root, $"backends/{id}.json"));
            graph.Edit("backends/" + id, b =>
            {
                b["code"] = id[..1];
                b["endpoint"] = "https://search.example.org/mcp";
                b["tools"]!["allow"] = new JsonArray("search", "read");
                if (id == "alpha")
                {
                    b.AsObject().Remove("backendSession");
                    b["tools"] = new JsonObject { ["allow"] = new JsonArray("search") };
                }
            });
        }
        revisions = new MappingRevisions(graph.Load());
        await revisions.InitializeAsync(db, Ct);
        db.ChangeTracker.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearPool((NpgsqlConnection)db.Database.GetDbConnection());
        await db.DisposeAsync();
        graph.Dispose();
    }

    private IBackendGrant Open(CallerContext? caller = null, string portal = "east", string backend = "alpha",
        IDataProtectionProvider? protection = null, string connection = "default") =>
        new PostgresGrantStore(options, protection ?? ring, graph.Load(), clock, revisions)
            .Open(portal, backend, caller ?? user, connection);

    private async Task PublishAsync()
    {
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        await revisions.PlanAsync(db, await Deployment.ReadAsync(db, Ct), Ct);
        await revisions.PublishAsync(db, Ct);
        await tx.CommitAsync(Ct);
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task NamedGrantUpgradeIsAtomicAndRejectsLegacyReadersAndRollback()
    {
        await using var old = new GrantDatabase(GrantDatabase.Options(await database.CreateAsync(Ct)));
        var migrator = old.GetService<IMigrator>();
        const string previous = "20261220010000_RegistrationBinding";
        await migrator.MigrateAsync(previous, Ct);
        await old.Database.ExecuteSqlRawAsync("""
            INSERT INTO backend_auth.grants
            SELECT portal, 'legacy', account::bytea, 'permission'::bytea, now() + interval '1 day'
            FROM (VALUES ('east','account-a'),('west','account-b')) old(portal,account);
            INSERT INTO backend_auth.logins VALUES ('login','east','pending',now() + interval '1 hour');
            INSERT INTO backend_auth.continuations ("Id","Payload","ExpiresAt") VALUES ('handle','pending',now() + interval '1 hour');
            INSERT INTO backend_auth.mappings VALUES ('portal:old',gen_random_uuid());
            CREATE TABLE backend_auth.named_grants (conflict integer);
            """, Ct);

        // A failure after truncation must roll back the entire transition. Keep traffic closed.
        await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(cancellationToken: Ct));
        Assert.Equal(previous, (await old.Database.GetAppliedMigrationsAsync(Ct)).Last());
        Assert.Equal(2, await old.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM backend_auth.grants""").SingleAsync(Ct));
        Assert.True(await old.Logins.AnyAsync(Ct));
        await old.Database.ExecuteSqlRawAsync("DROP TABLE backend_auth.named_grants", Ct);
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.False(await old.Grants.AnyAsync(Ct));
        Assert.False(await old.Logins.AnyAsync(Ct));
        Assert.False(await old.Mappings.AnyAsync(Ct));
        Assert.False(await old.Continuations.AnyAsync(Ct));
        await Assert.ThrowsAsync<PostgresException>(() => old.Database.ExecuteSqlRawAsync("SELECT 1 FROM backend_auth.grants", Ct));
        await Assert.ThrowsAsync<PostgresException>(() => old.Database.ExecuteSqlRawAsync("SELECT 1 FROM backend_auth.mappings", Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => migrator.MigrateAsync(previous, Ct));
        await migrator.MigrateAsync(cancellationToken: Ct);
        Assert.False(await old.Grants.AnyAsync(Ct));
        await old.Database.ExecuteSqlRawAsync("CREATE TABLE backend_auth.grants (legacy integer)", Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MappingRevisions(graph.Load()).InitializeAsync(old, Ct));
    }

    private Task<GrantDatabase.Grant> Row() => db.Grants.AsNoTracking().SingleAsync(Ct);

    private static async Task<bool> Rotate(IBackendGrant grant, Guid version, BackendTokens tokens)
    {
        if (await grant.TryLeaseAsync(version, TimeSpan.FromMinutes(1), Ct) is not { } lease)
            return false;
        if (await lease.CommitAsync(tokens, Ct))
            return true;
        await lease.ReleaseAsync(Ct);
        return false;
    }

    private BackendTokens Tokens(string name = "first") =>
        new("seeded-access-" + name, Now.AddMinutes(30), "seeded-refresh-" + name);

    private static async Task<IGrantTransaction> Pending(IBackendGrant grant)
    {
        var state = await grant.BeginAsync("seeded-browser", "seeded-verifier", Ct);
        Assert.NotNull(state);
        return (await grant.TakeAsync("seeded-browser", state, Ct))!;
    }

    private async Task<GrantSnapshot> Connect(IBackendGrant grant, string name = "first", BackendTokens? tokens = null)
    {
        Assert.True(await (await Pending(grant)).CommitAsync(tokens ?? Tokens(name), ["issues.read"], "seeded-" + name, Ct));
        return (await grant.ReadAsync(Ct))!;
    }

    [Fact]
    public async Task SharedEndpointIsolatesBothPortalsBothBackendsPrincipalsAndClientApprovals()
    {
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"name":"alpha","connection":"west"}]"""));
        revisions = new MappingRevisions(graph.Load());
        await PublishAsync();
        IBackendGrant Separate(CallerContext client, string portal, string backend) =>
            Open(client, portal, backend, connection: portal == "west" ? "west" : "default");
        var connections = new[]
        {
            (user, "east", "alpha", "A1", 24), (user, "east", "beta", "A2", 8),
            (user, "west", "alpha", "B1", 24), (other, "east", "alpha", "A3", 24)
        };
        var before = new Dictionary<string, GrantSnapshot>();
        foreach (var (caller, portal, backend, name, hours) in connections)
        {
            var record = await Connect(Separate(caller, portal, backend), name);
            Assert.Equal("seeded-access-" + name, record.Access(Now));
            Assert.Equal("seeded-refresh-" + name, record.Refresh(Now));
            before.Add(name, record);
            Assert.Equal(Now.AddHours(hours), record.Deadline);
            Assert.Equal(record.Deadline, record.StoredUntil);
            Assert.Equal(["issues.read"], record.Scopes);
            if (name is "A1" or "B1")
                Assert.True(await Separate(OtherClient, portal, backend).ApproveAsync(record.Generation, Ct));
        }

        async Task Verify()
        {
            foreach (var (caller, portal, backend, name, _) in connections)
            {
                var record = (await Separate(caller, portal, backend).ReadAsync(Ct))!;
                Assert.Equal(before[name].Version, record.Version);
                Assert.Equal(before[name].Deadline, record.Deadline);
                Assert.Equal(before[name].Account, record.Account);
                Assert.Equal(before[name].Access(Now), record.Access(Now));
                Assert.Equal(before[name].Refresh(Now), record.Refresh(Now));
                var otherClient = caller with { OAuthClientId = OtherClient.OAuthClientId };
                var separate = (await Separate(otherClient, portal, backend).ReadAsync(Ct))!;
                Assert.Equal(separate.Approved ? record.Access(Now) : null, separate.Access(Now));
                Assert.Equal(separate.Approved ? record.Refresh(Now) : null, separate.Refresh(Now));
                Assert.Equal(record.Account is "seeded-A1" or "seeded-B1", separate.Approved);
            }
        }
        await Verify();
        clock.Advance(TimeSpan.FromMinutes(1));
        var stale = before["A1"];
        before["A1"] = await Connect(Open(), "replacement");
        Assert.False(await Open(OtherClient).ApproveAsync(stale.Generation, Ct));
        Assert.False(await Open().RemoveAsync(stale.Generation, Ct));
        await Verify();
        Assert.Equal(4, await db.Grants.CountAsync(Ct));
        Assert.Throws<InvalidOperationException>(() => Open(portal: "west", backend: "beta"));
        Assert.Throws<InvalidOperationException>(() => Open(user with { Identity = user.Identity with { IsApplication = true } }));
        Assert.Throws<InvalidOperationException>(() => Open(user with { Identity = user.Identity with { TenantId = Guid.NewGuid() } }));
        Assert.Throws<InvalidOperationException>(() => Open(user with { Roles = [] }));
        Assert.Throws<InvalidOperationException>(() => Open(user with { OAuthClientId = "not-registered" }));
        Assert.Null(await Open(user with { Identity = user.Identity with { Environment = "other" } }).ReadAsync(Ct));
    }

    [Fact]
    public async Task SharedApprovalSeparatesCollidingClientIdsAcrossPortalsAndCancelsOnlyItsOwnWork()
    {
        var client = user.EntraApplicationId.ToString();
        var proxy = user with { OAuthClientId = client };
        graph.Edit("clients/cli", p => p["clientId"] = client);
        revisions = new MappingRevisions(graph.Load());
        await PublishAsync();
        var east = Open();
        var west = Open(portal: "west");
        var eastProxy = Open(proxy);
        var westProxy = Open(proxy, "west");
        var before = await Connect(east);
        foreach (var grant in new[] { eastProxy, west, westProxy })
        {
            var retained = (await grant.ReadAsync(Ct))!;
            Assert.Equal(before.Generation, retained.Generation);
            Assert.Null(retained.Access(Now));
            Assert.Null(retained.Refresh(Now));
            Assert.Null(await grant.TryLeaseAsync(before.Version, TimeSpan.FromMinutes(1), Ct));
            Assert.True(await grant.ApproveAsync(before.Generation, Ct));
        }
        var a = await Pending(east);
        var b = await Pending(eastProxy);
        var c = await Pending(westProxy);
        var old = await east.TryLeaseAsync(before.Version, TimeSpan.FromMinutes(1), Ct);
        Assert.NotNull(old);
        Assert.True(await east.WithdrawAsync(before.Generation, Ct));
        Assert.False(await a.CommitAsync(Tokens(), [], null, Ct));
        Assert.True((await eastProxy.ReadAsync(Ct))!.Approved);
        Assert.True(await east.ApproveAsync(before.Generation, Ct));
        Assert.NotEqual(before.Approval, (await east.ReadAsync(Ct))!.Approval);
        Assert.False(await old.StartExchangeAsync(Ct));
        Assert.True(await east.RemovePortalAsync(before.Generation, Ct));
        Assert.False(await b.CommitAsync(Tokens(), [], null, Ct));
        Assert.False((await east.ReadAsync(Ct))!.Approved);
        Assert.False((await eastProxy.ReadAsync(Ct))!.Approved);
        Assert.True((await west.ReadAsync(Ct))!.Approved);
        Assert.True((await westProxy.ReadAsync(Ct))!.Approved);
        Assert.True(await c.CommitAsync(Tokens("west"), [], null, Ct));
        Assert.False((await west.ReadAsync(Ct))!.Approved);
        Assert.Equal("seeded-access-west", (await westProxy.ReadAsync(Ct))!.Access(Now));
        Assert.False(await east.RemovePortalAsync(before.Generation, Ct));
    }

    [Fact]
    public async Task SharedFirstLoginIsFencedAcrossPortalsAndSurvivesOnlyUnrelatedRemoval()
    {
        var east = Open();
        var west = Open(portal: "west");
        var old = await Pending(east);
        var other = await Pending(west);
        Assert.True(await east.RemovePortalAsync(null, Ct));
        Assert.False(await old.CommitAsync(Tokens(), [], null, Ct));
        Assert.True(await other.CommitAsync(Tokens(), [], null, Ct));
        var generation = (await west.ReadAsync(Ct))!.Generation;
        Assert.True(await east.RemoveAsync(generation, Ct));
        var first = await Pending(west);
        var second = await Pending(east);
        Assert.True(await west.RemoveAsync(null, Ct));
        Assert.False(await first.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await second.CommitAsync(Tokens(), [], null, Ct));
        Assert.Null(await east.ReadAsync(Ct));
        first = await Pending(west);
        second = await Pending(east);
        Assert.True(await first.CommitAsync(Tokens("west"), [], null, Ct));
        Assert.False(await second.CommitAsync(Tokens(), [], null, Ct));
        Assert.False((await east.ReadAsync(Ct))!.Approved);
        Assert.Equal("seeded-access-west", (await west.ReadAsync(Ct))!.Access(Now));
    }

    [Fact]
    public async Task MappingRevisionsPreserveEquivalentAssignmentsAndOtherPortalApprovals()
    {
        var previous = Open();
        var east = await Connect(previous);
        var west = (await Open(portal: "west").ReadAsync(Ct))!;
        Assert.False(west.Approved);
        Assert.Equal(east.Generation, west.Generation);
        Assert.True(await Open(portal: "west").ApproveAsync(west.Generation, Ct));
        async Task Reload(string assignment)
        {
            graph.Edit("portals/east", p => p["backends"]![0] = JsonNode.Parse(assignment));
            revisions = new MappingRevisions(graph.Load());
            await PublishAsync();
            var unaffected = await Open(portal: "west").ReadAsync(Ct);
            Assert.True(unaffected!.Approved);
            Assert.Equal(west.Generation, unaffected.Generation);
        }

        await Reload("""{"name":"alpha"}""");
        await Assert.ThrowsAsync<GrantStoreException>(() => previous.WithdrawAsync(east.Generation, Ct));
        Assert.True((await Open().ReadAsync(Ct))!.Approved);
        await Reload("""{"name":"alpha","tools":{"allow":["search","other"],"deny":["absent"]}}""");
        Assert.True((await Open().ReadAsync(Ct))!.Approved);
        await Reload("""{"name":"alpha","tools":{"allow":[]}}""");
        var retained = await Open().ReadAsync(Ct);
        Assert.Equal(east.Generation, retained!.Generation);
        Assert.False(retained.Approved);
        Assert.Null(retained.Access(Now));
        Assert.Null(await Open().TryLeaseAsync(retained.Version, TimeSpan.FromMinutes(1), Ct));
        await Reload("""{"name":"alpha"}""");
        Assert.False((await Open().ReadAsync(Ct))!.Approved);
    }

    [Fact]
    public async Task MappingPortalEditsRetireOnlyTheAffectedWizardAndLeaveApprovalsAlone()
    {
        await Connect(Open());
        var east = await Open().BeginAsync("browser", "seeded-verifier", Ct);
        var west = await Open(portal: "west").BeginAsync("browser", "seeded-verifier", Ct);
        Assert.NotNull(east);
        Assert.NotNull(west);

        async Task Reload(string assignments, bool eastPending)
        {
            graph.Edit("portals/east", p => p["backends"] = JsonNode.Parse(assignments));
            revisions = new MappingRevisions(graph.Load());
            await PublishAsync();
            Assert.True((await Open().ReadAsync(Ct))!.Approved);
            var status = (await Open().InspectAsync(Ct))!;
            Assert.Equal(eastPending, status.Portals.Single(p => p.Authority == "east.example.org").Pending);
            Assert.True((await Open(portal: "west").InspectAsync(Ct))!.LoginPending);
        }

        await Reload("""[{"name":"alpha"},{"name":"beta"}]""", true);
        await Reload("""[{"name":"beta"},{"name":"alpha"}]""", false);
        await Reload("""[{"name":"alpha"},{"name":"beta"}]""", false);
        Assert.Null(await Open().TakeAsync("browser", east, Ct));
        Assert.NotNull(await Open(portal: "west").TakeAsync("browser", west, Ct));
    }

    [Fact]
    public async Task NamedGrantRejectsLegacyProtection()
    {
        var current = await Connect(Open());
        var row = await Row();
        // Install the prior protected client-only format over the same grant.
        var purpose = "permissions:" + PostgresGrantStore.Digest(new { current.Generation, current.Account, current.Scopes });
        var legacy = ring.CreateProtector("backend-grants-v1", row.Owner, row.Binding, purpose)
            .Protect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { PostgresGrantStore.Digest(user.ClientKey) }));
        await db.Grants.ExecuteUpdateAsync(update => update.SetProperty(g => g.Permissions, legacy), Ct);
        var grant = Open();
        await Assert.ThrowsAsync<GrantStoreException>(() => grant.ReadAsync(Ct));
        await Assert.ThrowsAsync<GrantStoreException>(() => grant.ApproveAsync(current.Generation, Ct));
    }

    [Fact]
    public async Task StorageExpiresOnTheServerAndOnlyCredentialWritesResetShortTtl()
    {
        graph.Edit("backends/alpha", b =>
        {
            b["backendSession"]!["maxDuration"] = "2h";
            b["backendSession"]!["storageTtl"] = "1h";
        });
        var grant = Open();
        var original = await Connect(grant);
        var start = Now;
        async Task Expires(DateTimeOffset at)
        {
            Assert.Equal(at, (await Row()).ExpiresAt);
            Assert.Equal(at, (await grant.ReadAsync(Ct))!.StoredUntil);
        }
        await Expires(start.AddHours(1));
        clock.Advance(TimeSpan.FromMinutes(30));
        var restarted = Open();
        var current = (await restarted.ReadAsync(Ct))!;
        Assert.Null(current.Access(Now));
        Assert.NotNull(current.Refresh(Now));
        Assert.False(await Rotate(Open(OtherClient), current.Version, Tokens()));
        Assert.True(await Open(OtherClient).ApproveAsync(current.Generation, Ct));
        Assert.False(await Rotate(grant, Guid.NewGuid(), Tokens()));
        Assert.False(await Rotate(grant, current.Version, new BackendTokens("seeded-expired", Now)));
        await Expires(start.AddHours(1));
        Assert.True(await Rotate(restarted, current.Version, Tokens("next")));
        await Expires(start.AddMinutes(90));
        clock.Advance(TimeSpan.FromMinutes(50));
        current = (await grant.ReadAsync(Ct))!;
        Assert.True(await Rotate(restarted, current.Version, Tokens("last")));
        await Expires(start.AddHours(2));
        current = (await Open(OtherClient).ReadAsync(Ct))!;
        Assert.Equal(original.AuthorizedAt, current.AuthorizedAt);
        Assert.Equal(original.Deadline, current.Deadline);
        Assert.Equal("seeded-access-last", current.Access(Now));
        clock.Advance(TimeSpan.FromMinutes(40));
        Assert.Null(await restarted.ReadAsync(Ct));
        Assert.False(await Rotate(grant, current.Version, Tokens()));
        Assert.Null(current.Refresh(Now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierGrantOrNonRefreshableTokenExpiryClosesTheConnection(bool refresh)
    {
        var end = Now.AddMinutes(1);
        var tokens = refresh ? new BackendTokens("a", Now.AddMinutes(5), "r", end) : new BackendTokens("b", end);
        var record = await Connect(Open(), tokens: tokens);
        Assert.Equal(end, (await Row()).ExpiresAt);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(record.Access(Now));
        Assert.Null(await Open().ReadAsync(Ct));
        Assert.False(await Rotate(Open(), record.Version, Tokens()));
    }

    [Fact]
    public async Task SingleUseClaimBindsBrowserClientAndOwnerAndCannotResurrectDeletedCredentials()
    {
        var one = Open();
        var two = Open();
        var state = await one.BeginAsync("browser", "seeded-pkce", Ct);
        Assert.NotNull(state);
        Assert.Null(await one.TakeAsync("foreign", state, Ct));
        Assert.Null(await Open(OtherClient).TakeAsync("browser", state, Ct));
        Assert.Null(await Open(backend: "beta").TakeAsync("browser", state, Ct));
        Assert.Null(await Open(portal: "west").TakeAsync("browser", state, Ct));
        var taken = await Task.WhenAll(one.TakeAsync("browser", state, Ct), two.TakeAsync("browser", state, Ct));
        var claim = Assert.Single(taken.OfType<IGrantTransaction>());
        Assert.Equal("seeded-pkce", claim.Verifier());
        Assert.True(await two.RemoveAsync(null, Ct));
        Assert.False(await claim.CommitAsync(Tokens(), [], null, Ct));
        var original = await Connect(one);
        var late = await Pending(two);
        var another = await two.BeginAsync("browser", "seeded-pkce", Ct);
        Assert.NotNull(another);
        Assert.True(await one.RemoveAsync(original.Generation, Ct));
        Assert.False(await db.Grants.AnyAsync(Ct));
        Assert.False(await db.Logins.AnyAsync(Ct));
        Assert.Null(await two.TakeAsync("browser", another, Ct));
        Assert.False(await Rotate(two, original.Version, Tokens()));
        var fresh = await Connect(one, "new");
        Assert.False(await late.CommitAsync(Tokens(), [], null, Ct));
        Assert.Equal(fresh.Version, (await one.ReadAsync(Ct))!.Version);
    }

    [Fact]
    public async Task OnlyOneConcurrentReplacementAndCredentialUpdateCanWin()
    {
        var one = Open();
        var two = Open();
        var a = await Pending(one);
        var b = await Pending(two);
        var commits = await Task.WhenAll(a.CommitAsync(Tokens("a"), [], null, Ct), b.CommitAsync(Tokens("b"), [], null, Ct));
        Assert.Single(commits, success => success);
        Assert.False(await a.CommitAsync(Tokens(), [], null, Ct));
        var version = (await one.ReadAsync(Ct))!.Version;
        var writes = await Task.WhenAll(Rotate(one, version, Tokens("1")), Rotate(two, version, Tokens("2")));
        Assert.Single(writes, success => success);
        Assert.Equal(writes[0] ? "seeded-access-1" : "seeded-access-2", (await two.ReadAsync(Ct))!.Access(Now));
    }

    [Fact]
    public async Task TransactionLifetimeAndBackendExpiryFenceOutstandingCallbacks()
    {
        var grant = Open();
        var pending = await Pending(grant);
        var state = await grant.BeginAsync("browser", "verifier", Ct);
        Assert.NotNull(state);
        var direct = await Open(user with { ExpiresAt = Now.AddMinutes(2) }).BeginAsync("browser", "v", Ct);
        Assert.NotNull(direct);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(await grant.TakeAsync("browser", direct, Ct));
        clock.Advance(TimeSpan.FromMinutes(8));
        Assert.Null(await grant.TakeAsync("browser", state, Ct));
        Assert.False(await pending.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await (await Pending(grant)).CommitAsync(new BackendTokens("missing", default), [], null, Ct));
        var original = await Connect(grant);
        var claim = await Pending(grant);
        clock.Advance(TimeSpan.FromHours(24));
        Assert.Null(await grant.ReadAsync(Ct));
        Assert.False(await claim.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await Rotate(grant, original.Version, Tokens()));
    }

    [Fact]
    public async Task SwappedTamperedOrEvictedRecordsNeverReleaseCredentials()
    {
        var alpha = Open();
        var beta = Open(backend: "beta");
        var before = await Connect(alpha);
        var original = await Row();
        await Connect(beta, "beta");
        var other = await db.Grants.AsNoTracking().SingleAsync(g => g.Owner != original.Owner, Ct);
        var target = db.Grants.Where(g => g.Owner == original.Owner);
        await target.ExecuteUpdateAsync(s => s.SetProperty(g => g.Payload, other.Payload), Ct);
        await Assert.ThrowsAsync<GrantStoreException>(() => alpha.ReadAsync(Ct));
        byte[] corrupt = "seeded-corrupt"u8.ToArray();
        await target.ExecuteUpdateAsync(s => s.SetProperty(g => g.Payload, corrupt), Ct);
        await Assert.ThrowsAsync<GrantStoreException>(() => alpha.ReadAsync(Ct));
        await target.ExecuteUpdateAsync(s => s.SetProperty(g => g.Payload, original.Payload)
            .SetProperty(g => g.Permissions, other.Permissions), Ct);
        await Assert.ThrowsAsync<GrantStoreException>(() => alpha.ReadAsync(Ct));
        await target.ExecuteUpdateAsync(s => s.SetProperty(g => g.Permissions, original.Permissions), Ct);
        var pending = await Pending(alpha);
        await target.ExecuteDeleteAsync(Ct);
        Assert.Null(await alpha.ReadAsync(Ct));
        Assert.False(await pending.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await Rotate(alpha, before.Version, Tokens()));
        Assert.Equal("seeded-access-beta", (await beta.ReadAsync(Ct))!.Access(Now));
    }

    [Fact]
    public async Task RotatedTrustOrDestinationCannotReadOldCredentialsOrRedeemState()
    {
        await Connect(Open());
        var state = await Open().BeginAsync("browser", "seeded-pkce", Ct);
        Assert.NotNull(state);
        await Assert.ThrowsAsync<GrantStoreException>(() => Open(protection: new EphemeralDataProtectionProvider()).ReadAsync(Ct));
        foreach (var (field, replacement) in new (string, JsonNode)[]
        {
            ("endpoint", "https://other.example.org/mcp"), ("allowPrivate", true),
            ("issuer", "https://new.example.org"), ("scopes", new JsonArray("admin"))
        })
        {
            var file = Path.Combine(graph.Root, "backends/alpha.json");
            var original = File.ReadAllText(file);
            graph.Edit("backends/alpha", b =>
            {
                var parent = field is "issuer" or "scopes" ? b["auth"]! : b;
                parent[field] = replacement;
            });
            var changed = Open();
            Assert.Null(await changed.ReadAsync(Ct));
            Assert.Null(await changed.TakeAsync("browser", state, Ct));
            File.WriteAllText(file, original);
        }
    }

    [Fact]
    public async Task StoredFieldsAndTelemetryExcludeCredentialsEvenOnPrimaryFailure()
    {
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        var output = Console.Out;
        using var capture = new StringWriter();
        string? state;
        var grant = Open();
        try
        {
            Console.SetOut(capture);
            using var telemetry = new PortalTelemetry(receiver.Endpoint);
            using var request = telemetry.Request(null);
            request.Routed(graph.Load().Portals["east.example.org"]);
            await Connect(grant);
            state = await grant.BeginAsync("seeded-browser", "seeded-verifier", Ct);
            Assert.NotNull(state);
            var row = await Row();
            var login = await db.Logins.SingleAsync(Ct);
            var stored = row.Owner + row.Binding + login.Owner + login.Id +
                Encoding.UTF8.GetString(row.Payload) + Encoding.UTF8.GetString(row.Permissions) +
                Encoding.UTF8.GetString(login.Payload);
            foreach (var secret in new[] { state, "seeded-", "issues.read", user.Identity.ObjectId.ToString(), user.ClientKey })
                Assert.DoesNotContain(secret, stored);

            await database.AllowConnectionsAsync(db.Database.GetDbConnection().Database, false, Ct);
            NpgsqlConnection.ClearPool((NpgsqlConnection)db.Database.GetDbConnection());
            var error = await Assert.ThrowsAsync<GrantStoreException>(() => grant.ReadAsync(Ct));
            Assert.Null(error.InnerException);
            request.Complete(Outcome.Unavailable);
        }
        finally
        {
            Console.SetOut(output);
        }

        Assert.Contains("Grants", receiver.Raw);
        Assert.Contains("Unavailable", receiver.Raw);
        foreach (var secret in new[] { state, "seeded-", user.Identity.ObjectId.ToString(), user.ClientKey, "backend_auth" })
            Assert.DoesNotContain(secret, capture + receiver.Raw);
    }

    private sealed class LostCommitReply : DbTransactionInterceptor
    {
        internal bool LoseNextReply;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (LoseNextReply)
            {
                LoseNextReply = false;
                throw new TimeoutException("seeded-ambiguous-commit");
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RefreshLostCommitReplyCannotReopenTheLeaseOrRestoreDisconnectedAccess()
    {
        var interceptor = new LostCommitReply();
        var faulty = new DbContextOptionsBuilder<GrantDatabase>(options).AddInterceptors(interceptor).Options;
        var owner = new PostgresGrantStore(faulty, ring, graph.Load(), clock, revisions).Open("east", "alpha", user);
        var replica = Open();
        var original = await Connect(replica);
        var lease = await owner.TryLeaseAsync(original.Version, TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(lease);
        Assert.True(await lease.StartExchangeAsync(Ct));
        interceptor.LoseNextReply = true;
        await Assert.ThrowsAsync<GrantStoreException>(() => lease.CommitAsync(Tokens("rotated"), Ct));
        var committed = (await replica.ReadAsync(Ct))!;
        Assert.Equal("seeded-refresh-rotated", committed.Refresh(Now));
        Assert.False(committed.RefreshPending);
        Assert.Equal(original.Deadline, committed.StoredUntil);
        Assert.False(await lease.ReleaseAsync(Ct));
        Assert.True(await replica.RemoveAsync(committed.Generation, Ct));
        Assert.False(await lease.CommitAsync(Tokens(), Ct));
        Assert.Null(await owner.ReadAsync(Ct));
    }

    [Fact]
    public async Task RefreshWindowTracksEachCredentialWriteAndInvalidTokenFencesItsVersion()
    {
        var grant = Open();
        var original = await Connect(grant);
        Assert.False(original.RefreshDue(Now.AddMinutes(29).AddTicks(-1)));
        Assert.True(original.RefreshDue(Now.AddMinutes(29)));
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.True(await Rotate(grant, original.Version, new("next", Now.AddSeconds(10), "refresh")));
        var rotated = (await grant.ReadAsync(Ct))!;
        Assert.False(rotated.RefreshDue(Now.AddSeconds(9).AddTicks(-1)));
        Assert.True(rotated.RefreshDue(Now.AddSeconds(9)));
        Assert.False(await grant.RejectAccessAsync(original.Version, Ct));
        Assert.Equal("next", (await grant.ReadAsync(Ct))!.Access(Now));
        Assert.True(await grant.RejectAccessAsync(rotated.Version, Ct));
        var rejected = (await grant.ReadAsync(Ct))!;
        Assert.Null(rejected.Access(Now));
        Assert.True(rejected.RefreshDue(Now));
        Assert.Equal(original.Deadline, rejected.StoredUntil);
        Assert.True(await Rotate(grant, rejected.Version, new("final", Now.AddSeconds(30))));
        var final = (await grant.ReadAsync(Ct))!;
        Assert.False(final.RefreshDue(Now.AddSeconds(29)));
        Assert.True(await grant.RejectAccessAsync(final.Version, Ct));
        Assert.Null(await grant.ReadAsync(Ct));
    }

    [Fact]
    public async Task RefreshTakeoverDistinguishesUnsentWorkFromAnUncertainRotation()
    {
        var grant = Open();
        var original = await Connect(grant);
        var lifetime = TimeSpan.FromSeconds(30);
        var abandoned = await grant.TryLeaseAsync(original.Version, lifetime, Ct);
        Assert.NotNull(abandoned);
        clock.Advance(lifetime);
        Assert.False(await abandoned.StartExchangeAsync(Ct));
        var owner = await Open().TryLeaseAsync(original.Version, lifetime, Ct);
        Assert.NotNull(owner);
        Assert.True(owner.IsTakeover);
        Assert.False(owner.RotationUncertain);
        Assert.True(await owner.StartExchangeAsync(Ct));
        Assert.False(await owner.StartExchangeAsync(Ct));
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(lifetime);
            var recovery = await Open().TryLeaseAsync(original.Version, lifetime, Ct);
            Assert.NotNull(recovery);
            Assert.True(recovery.RotationUncertain);
            Assert.False(await recovery.StartExchangeAsync(Ct));
            Assert.False(await recovery.CommitAsync(Tokens(), Ct));
            Assert.False(await recovery.ReleaseAsync(Ct));
            Assert.False(await owner.CommitAsync(Tokens(), Ct));
            Assert.Equal(original.StoredUntil, (await grant.ReadAsync(Ct))!.StoredUntil);
            if (i == 1)
                Assert.True(await recovery.RevokeAsync(Ct));
        }
        Assert.Null(await grant.ReadAsync(Ct));
    }

    [Fact]
    public async Task ExpiringLeaseFencesLateSuccessAndRevocationAcrossTakeoverReplacementAndDisconnect()
    {
        var a = Open();
        var b = Open();
        var lifetime = TimeSpan.FromMinutes(1);
        var original = await Connect(a);
        var attempts = await Task.WhenAll(a.TryLeaseAsync(original.Version, lifetime, Ct),
            b.TryLeaseAsync(original.Version, lifetime, Ct));
        var first = Assert.Single(attempts.OfType<IRefreshLease>());
        Assert.False(first.IsTakeover);
        clock.Advance(lifetime);
        Assert.False(await first.CommitAsync(Tokens(), Ct));
        var winner = await b.TryLeaseAsync(original.Version, lifetime, Ct);
        Assert.NotNull(winner);
        Assert.True(winner.IsTakeover);
        Assert.False(await first.RevokeAsync(Ct));
        Assert.False(await first.ReleaseAsync(Ct));
        Assert.Equal(original.StoredUntil, (await a.ReadAsync(Ct))!.StoredUntil);
        Assert.True(await winner.CommitAsync(Tokens("rotated"), Ct));
        Assert.False(await winner.RevokeAsync(Ct));
        var rotated = (await a.ReadAsync(Ct))!;
        Assert.Equal("seeded-refresh-rotated", rotated.Refresh(Now));
        var stale = await b.TryLeaseAsync(rotated.Version, lifetime, Ct);
        Assert.NotNull(stale);
        var replacement = await Connect(a, "new");
        Assert.False(await stale.RevokeAsync(Ct));
        Assert.False(await stale.CommitAsync(Tokens(), Ct));
        var lost = await b.TryLeaseAsync(replacement.Version, lifetime, Ct);
        Assert.NotNull(lost);
        Assert.True(await a.RemoveAsync(replacement.Generation, Ct));
        var fresh = await Connect(a, "fresh");
        Assert.False(await lost.RevokeAsync(Ct));
        Assert.False(await lost.CommitAsync(Tokens(), Ct));
        var pending = await Pending(b);
        var revoke = await b.TryLeaseAsync(fresh.Version, lifetime, Ct);
        Assert.NotNull(revoke);
        Assert.True(await revoke.RevokeAsync(Ct));
        Assert.False(await pending.CommitAsync(Tokens(), [], null, Ct));
        Assert.Null(await a.ReadAsync(Ct));
    }

    [Fact]
    public async Task ConcurrentApprovalsCannotEscapeTheirGenerationOrResetExpiry()
    {
        var original = await Connect(Open());
        clock.Advance(TimeSpan.FromMinutes(2));
        var another = Open(user with { EntraApplicationId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa") });
        var approved = await Task.WhenAll(another.ApproveAsync(original.Generation, Ct),
            Open(OtherClient).ApproveAsync(original.Generation, Ct));
        Assert.All(approved, Assert.True);
        Assert.True((await another.ReadAsync(Ct))!.Approved);
        Assert.True((await Open(OtherClient).ReadAsync(Ct))!.Approved);
        Assert.Equal(original.StoredUntil, (await Row()).ExpiresAt);
        var claim = await Pending(Open());
        var race = await Task.WhenAll(another.ApproveAsync(original.Generation, Ct),
            claim.CommitAsync(Tokens("new"), ["expanded"], "different", Ct));
        Assert.True(race[1]);
        Assert.False((await another.ReadAsync(Ct))!.Approved);
        Assert.False((await Open(OtherClient).ReadAsync(Ct))!.Approved);
        Assert.Equal(["expanded"], (await Open().ReadAsync(Ct))!.Scopes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupSkipsReplacementOrDisconnectInProgress(bool replace)
    {
        var grant = Open();
        var current = await Connect(grant);
        var pending = await Pending(grant);
        using var telemetry = new PortalTelemetry(null);
        using var cleanup = new GrantCleanup(options, clock, telemetry, revisions: revisions);
        await using (var tx = await db.Database.BeginTransactionAsync(Ct))
        {
            await db.Database.ExecuteSqlRawAsync("SELECT * FROM backend_auth.named_grants FOR UPDATE", Ct);
            var change = replace ? pending.CommitAsync(Tokens("new"), [], null, Ct) : grant.RemoveAsync(current.Generation, Ct);
            Assert.False(await cleanup.SweepAsync(Ct));
            Assert.False(change.IsCompleted);
            await tx.CommitAsync(Ct);
            Assert.True(await change);
        }
        Assert.False(await cleanup.SweepAsync(Ct));
        if (replace)
        {
            var next = (await grant.ReadAsync(Ct))!;
            Assert.NotEqual(current.Generation, next.Generation);
            Assert.Equal("seeded-access-new", next.Access(Now));
            Assert.False(await grant.RemoveAsync(current.Generation, Ct));
        }
        else
        {
            Assert.Null(await grant.ReadAsync(Ct));
            Assert.False(await pending.CommitAsync(Tokens("late"), [], null, Ct));
        }
    }

    [Fact]
    public async Task IndexedCleanupIsBoundedCancellableAndSafeDuringRenewal()
    {
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexdef AS "Value" FROM pg_indexes WHERE schemaname = 'backend_auth'
            """).ToListAsync(Ct);
        Assert.Equal(3, indexes.Count(i => i.Contains("\"ExpiresAt\"")));
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using (var telemetry = new PortalTelemetry(receiver.Endpoint))
        {
            var a = new GrantCleanup(options, clock, telemetry);
            var b = new GrantCleanup(options, clock, telemetry);
            var interactions = new PostgresContinuations(options, ring, clock);
            var handle = await interactions.SaveAsync("operation", "test"u8.ToArray(), Now.AddSeconds(5), Ct);
            clock.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidDataException>(() => interactions.TakeAsync("operation", handle, Ct));
            await interactions.SaveAsync("operation", "test"u8.ToArray(), Now.AddSeconds(5), Ct);
            clock.Advance(TimeSpan.FromSeconds(5));
            var count = GrantCleanup.BatchSize * 2 + 5;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO backend_auth.named_grants
                SELECT i::text, 'old', 'old'::bytea, 'old'::bytea, now()
                FROM generate_series(1, {count}) AS i;
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO backend_auth.logins
                SELECT i::text, 'old', 'old'::bytea, now()
                FROM generate_series(1, {count}) AS i;
                """, Ct);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.SweepAsync(cancelled.Token));
            Assert.True(await a.SweepAsync(Ct));
            Assert.False(await db.Continuations.AnyAsync(Ct));
            Assert.Equal(count - GrantCleanup.BatchSize, await db.Grants.CountAsync(Ct));
            Assert.Equal(count - GrantCleanup.BatchSize, await db.Logins.CountAsync(Ct));

            graph.Edit("backends/alpha", g => g["backendSession"]!["storageTtl"] = "5m");
            var grant = Open();
            var first = await Connect(grant);
            clock.Advance(TimeSpan.FromMinutes(4));
            var write = Rotate(grant, first.Version, Tokens("renewal"));
            await Task.WhenAll(a.SweepAsync(Ct), b.SweepAsync(Ct), write);
            Assert.True(await write);
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.False(await a.SweepAsync(Ct));
            Assert.Equal("seeded-access-renewal", (await grant.ReadAsync(Ct))!.Access(Now));
            var renewed = await Row();
            var pending = await Pending(grant);
            clock.Advance(TimeSpan.FromMinutes(4));
            Assert.Null(await grant.ReadAsync(Ct));
            Assert.False(await grant.ApproveAsync(first.Generation, Ct));
            Assert.Equal(Now, renewed.ExpiresAt);
            await Task.WhenAll(a.SweepAsync(Ct), b.SweepAsync(Ct));
            Assert.False(await db.Logins.AnyAsync(Ct));
            Assert.False(await db.Grants.AnyAsync(Ct));
            await Connect(grant);
            Assert.False(await pending.CommitAsync(Tokens(), [], null, Ct));
        }
        Assert.Contains("GrantCleanup", receiver.Raw);
        Assert.Contains("portal.grants.removed", receiver.Raw);
        Assert.Contains("portal.grants.backlog", receiver.Raw);
        Assert.Contains("portal.cleanup.lag", receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
    }

    [Fact]
    public async Task AllowedTenantsWithTheSameObjectIdAndPolicyCutoversCannotShareCredentials()
    {
        var tenant = Guid.NewGuid();
        graph.Edit("policies/engineering", p => p["tenants"]!.AsArray().Add(tenant.ToString()));
        var other = user with { Identity = user.Identity with { TenantId = tenant } };
        var current = await Connect(Open());
        Assert.Null(await Open(other).ReadAsync(Ct));
        await Connect(Open(other), "foreign");
        Assert.Equal(current.Version, (await Open().ReadAsync(Ct))!.Version);
        var pending = await Open().BeginAsync("browser", "seeded-verifier", Ct);
        Assert.NotNull(pending);
        graph.Edit("policies/engineering", p => p["anyRole"] = new JsonArray("Engineer"));
        revisions = new MappingRevisions(graph.Load());
        await PublishAsync();
        var retained = (await Open().ReadAsync(Ct))!;
        Assert.Equal(current.Version, retained.Version);
        Assert.False(retained.Approved);
        Assert.Null(retained.Access(Now));
        Assert.Null(await Open().TakeAsync("browser", pending, Ct));
        var fresh = await Connect(Open(), "replacement");
        Assert.Equal("seeded-access-replacement", fresh.Access(Now));
    }

    [Fact]
    public async Task ShortStorageDeadlineFencesConcurrentLoginAndLeaseEvenBeforeCleanup()
    {
        graph.Edit("backends/alpha", b => b["backendSession"]!["storageTtl"] = "2m");
        var grant = Open();
        var original = await Connect(grant);
        var claim = await Pending(grant);
        var lease = await grant.TryLeaseAsync(original.Version, TimeSpan.FromMinutes(5), Ct);
        Assert.NotNull(lease);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await claim.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await lease.CommitAsync(Tokens(), Ct));
        Assert.False(await lease.RevokeAsync(Ct));
        Assert.Equal(Now, (await Row()).ExpiresAt);
        var next = await Connect(grant, "next");
        Assert.NotEqual(original.Generation, next.Generation);
        Assert.False(await claim.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await lease.RevokeAsync(Ct));
    }

    [Fact]
    public async Task AuthoritativeReadWithholdsExpiredBearerEvenWhenReplicaRunsBehind()
    {
        var grant = Open();
        var end = Now.AddMinutes(1);
        var slow = end.AddMilliseconds(-1);
        var current = await Connect(grant, tokens: new BackendTokens("seeded-live", end, "seeded-refresh"));
        Assert.Equal("seeded-live", current.Access(slow));
        var unapproved = (await Open(OtherClient).ReadAsync(Ct))!;
        Assert.False(unapproved.Approved);
        Assert.Null(unapproved.Access(slow));
        Assert.Null(unapproved.Refresh(slow));
        clock.Advance(TimeSpan.FromMinutes(1));
        foreach (var delay in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1) })
        {
            clock.Advance(delay);
            var expired = (await grant.ReadAsync(Ct))!;
            Assert.True(expired.Approved);
            Assert.Null(expired.Access(slow));
            Assert.Equal("seeded-refresh", expired.Refresh(slow));
        }
    }

    [Fact]
    public async Task ExpiredCallerCannotUseAnExistingHandleOrCommitAConsumedClaim()
    {
        var caller = Open(user with { ExpiresAt = Now.AddMinutes(1) });
        var current = await Connect(caller);
        var claim = await Pending(caller);
        var state = await caller.BeginAsync("browser", "seeded-pkce", Ct);
        Assert.NotNull(state);
        var lease = await caller.TryLeaseAsync(current.Version, TimeSpan.FromMinutes(2), Ct);
        Assert.NotNull(lease);
        var before = await Row();
        clock.Advance(TimeSpan.FromMinutes(1));

        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using (var telemetry = new PortalTelemetry(receiver.Endpoint))
        using (var request = telemetry.Request(null))
        {
            Assert.False(await claim.CommitAsync(Tokens("late"), [], null, Ct));
            Assert.Null(await caller.ReadAsync(Ct));
            Assert.Null(await caller.BeginAsync("browser", "seeded-verifier", Ct));
            Assert.Null(await caller.TakeAsync("browser", state, Ct));
            Assert.False(await caller.ApproveAsync(current.Generation, Ct));
            Assert.Null(await caller.TryLeaseAsync(current.Version, TimeSpan.FromMinutes(1), Ct));
            Assert.False(await lease.CommitAsync(Tokens("late"), Ct));
            Assert.False(await lease.ReleaseAsync(Ct));
            Assert.False(await lease.RevokeAsync(Ct));
            Assert.False(await caller.RemoveAsync(current.Generation, Ct));
            request.Complete(Outcome.Success);
        }
        Assert.Contains("Expired", receiver.Raw);
        Assert.DoesNotContain("Unavailable", receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
        var after = await Row();
        Assert.Equal(before.Payload, after.Payload);
        Assert.Equal(before.Permissions, after.Permissions);
        Assert.Equal(2, await db.Logins.CountAsync(Ct));
        Assert.Equal(current.Version, (await Open().ReadAsync(Ct))!.Version);
    }
}

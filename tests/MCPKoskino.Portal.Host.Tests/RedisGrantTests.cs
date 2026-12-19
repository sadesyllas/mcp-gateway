using System.Text;
using System.Text.Json.Nodes;
using MCPKoskino.Core;
using MCPKoskino.Observability;
using MCPKoskino.Redis;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed class RedisGrantTests : IAsyncLifetime
{
    private readonly RedisContainer redis = new RedisBuilder("redis:8.8-alpine").Build();
    private readonly ExampleGraph graph = new();
    private readonly Clock clock = new();
    private readonly IDataProtectionProvider ring = new EphemeralDataProtectionProvider();
    private readonly CallerContext user = new(new("public", false, Guid.NewGuid(), Guid.NewGuid()),
        Guid.NewGuid(), Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(2), ["mcp.access"], [], []);
    private ConnectionMultiplexer first = null!;
    private ConnectionMultiplexer second = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private IDatabase Db => first.GetDatabase();
    private CallerContext OtherClient => user with { OAuthClientId = user.EntraApplicationId.ToString() };
    private DateTimeOffset Now => clock.GetUtcNow();

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan by) => now += by;
    }

    public async ValueTask InitializeAsync()
    {
        await redis.StartAsync(Ct);
        first = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        second = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        File.WriteAllText(Path.Combine(graph.Secrets, "proxy_secret"), "seeded-proxy");
        var local = JsonNode.Parse(File.ReadAllText(Path.Combine(graph.Root, "local/portals/atlassian-mcp.json")))!;
        foreach (var portal in new[] { "east", "west" })
            graph.Edit("portals/" + portal, p =>
            {
                p["oauth"] = local["oauth"]!.DeepClone();
                p["apiAudiences"] = local["apiAudiences"]!.DeepClone();
                p["backends"] = portal == "east" ? new JsonArray("alpha", "beta") : new JsonArray("alpha");
            });
        foreach (var id in new[] { "alpha", "beta" })
        {
            File.Copy(Path.Combine(graph.Root, "backends/issues.json"), Path.Combine(graph.Root, $"backends/{id}.json"));
            graph.Edit("backends/" + id, b =>
            {
                b["id"] = id;
                b["code"] = id[..1];
                b["endpoint"] = "https://search.example.org/mcp";
                b["settings"]!["allow"] = new JsonArray("search", "read");
                if (id == "alpha")
                    b["settings"] = new JsonObject { ["allow"] = new JsonArray("search") };
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        await first.DisposeAsync();
        await second.DisposeAsync();
        await redis.DisposeAsync();
        graph.Dispose();
    }

    private IBackendGrant Open(CallerContext? caller = null, string portal = "east", string backend = "alpha",
        bool replica = false, IDataProtectionProvider? protection = null) =>
        new RedisGrantStore(replica ? second : first, protection ?? ring, graph.Load(), clock)
            .Open(portal, backend, caller ?? user);

    private RedisKey[] Keys() => first.GetServer(first.GetEndPoints()[0]).Keys(pattern: "grants:*").ToArray();

    private BackendTokens Tokens(string name = "first") =>
        new("seeded-access-" + name, Now.AddMinutes(30), "seeded-refresh-" + name);

    private static async Task<IGrantTransaction> Pending(IBackendGrant grant)
    {
        var state = await grant.BeginAsync("seeded-browser", "seeded-verifier", Ct);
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
        var connections = new[]
        {
            (user, "east", "alpha", "A1", 24), (user, "east", "beta", "A2", 8),
            (user, "west", "alpha", "B1", 24), (other, "east", "alpha", "A3", 24)
        };
        var before = new Dictionary<string, GrantSnapshot>();
        foreach (var (caller, portal, backend, name, hours) in connections)
        {
            var record = await Connect(Open(caller, portal, backend), name);
            Assert.Equal("seeded-access-" + name, record.Access(Now));
            Assert.Equal("seeded-refresh-" + name, record.Refresh(Now));
            before.Add(name, record);
            Assert.Equal(Now.AddHours(hours), record.Deadline);
            Assert.Equal(record.Deadline, record.StoredUntil);
            Assert.Equal(["issues.read"], record.Scopes);
            if (name is "A1" or "B1")
                Assert.True(await Open(OtherClient, portal, backend).ApproveAsync(record.Generation, Ct));
        }

        async Task Verify()
        {
            foreach (var (caller, portal, backend, name, _) in connections)
            {
                var record = (await Open(caller, portal, backend, replica: true).ReadAsync(Ct))!;
                Assert.Equal(before[name].Version, record.Version);
                Assert.Equal(before[name].Deadline, record.Deadline);
                Assert.Equal(before[name].Account, record.Account);
                Assert.Equal(before[name].Access(Now), record.Access(Now));
                Assert.Equal(before[name].Refresh(Now), record.Refresh(Now));
                var otherClient = caller with { OAuthClientId = OtherClient.OAuthClientId };
                var separate = (await Open(otherClient, portal, backend).ReadAsync(Ct))!;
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
        Assert.Equal(4, Keys().Length);
        Assert.Throws<InvalidOperationException>(() => Open(portal: "west", backend: "beta"));
        Assert.Throws<InvalidOperationException>(() => Open(user with { Identity = user.Identity with { IsApplication = true } }));
        Assert.Null(await Open(user with { Identity = user.Identity with { TenantId = Guid.NewGuid() } }).ReadAsync(Ct));
        Assert.Null(await Open(user with { Identity = user.Identity with { Environment = "other" } }).ReadAsync(Ct));
    }

    [Fact]
    public async Task StorageExpiresOnTheServerAndOnlyCredentialWritesResetShortTtl()
    {
        graph.Edit("backends/alpha", b =>
        {
            b["settings"]!["maxSessionTime"] = "02:00:00";
            b["settings"]!["storageTtl"] = "01:00:00";
        });
        var grant = Open();
        var original = await Connect(grant);
        var key = Assert.Single(Keys());
        var start = Now;
        async Task Expires(DateTimeOffset at)
        {
            Assert.Equal(at.UtcDateTime, await Db.KeyExpireTimeAsync(key));
            Assert.Equal(at, (await grant.ReadAsync(Ct))!.StoredUntil);
        }
        await Expires(start.AddHours(1));
        clock.Advance(TimeSpan.FromMinutes(30));
        var restarted = Open(replica: true);
        var current = (await restarted.ReadAsync(Ct))!;
        Assert.Null(current.Access(Now));
        Assert.NotNull(current.Refresh(Now));
        Assert.False(await Open(OtherClient).UpdateAsync(current.Version, Tokens(), Ct));
        Assert.True(await Open(OtherClient).ApproveAsync(current.Generation, Ct));
        Assert.False(await grant.UpdateAsync(Guid.NewGuid(), Tokens(), Ct));
        Assert.False(await grant.UpdateAsync(current.Version, new BackendTokens("seeded-expired", Now), Ct));
        await Expires(start.AddHours(1));
        Assert.True(await restarted.UpdateAsync(current.Version, Tokens("next"), Ct));
        await Expires(start.AddMinutes(90));
        clock.Advance(TimeSpan.FromMinutes(50));
        current = (await grant.ReadAsync(Ct))!;
        Assert.True(await restarted.UpdateAsync(current.Version, Tokens("last"), Ct));
        await Expires(start.AddHours(2));
        current = (await Open(OtherClient).ReadAsync(Ct))!;
        Assert.Equal(original.AuthorizedAt, current.AuthorizedAt);
        Assert.Equal(original.Deadline, current.Deadline);
        Assert.Equal("seeded-access-last", current.Access(Now));
        clock.Advance(TimeSpan.FromMinutes(40));
        Assert.Null(await restarted.ReadAsync(Ct));
        Assert.False(await grant.UpdateAsync(current.Version, Tokens(), Ct));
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
        Assert.Equal(end.UtcDateTime, await Db.KeyExpireTimeAsync(Assert.Single(Keys())));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(record.Access(Now));
        Assert.Null(await Open().ReadAsync(Ct));
        Assert.False(await Open().UpdateAsync(record.Version, Tokens(), Ct));
    }

    [Fact]
    public async Task SingleUseClaimBindsBrowserClientAndOwnerAndCannotResurrectDeletedCredentials()
    {
        var one = Open();
        var two = Open(replica: true);
        var state = await one.BeginAsync("browser", "seeded-pkce", Ct);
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
        Assert.True(await one.RemoveAsync(original.Generation, Ct));
        Assert.Empty(Keys());
        Assert.Null(await two.TakeAsync("browser", another, Ct));
        Assert.False(await two.UpdateAsync(original.Version, Tokens(), Ct));
        var fresh = await Connect(one, "new");
        Assert.False(await late.CommitAsync(Tokens(), [], null, Ct));
        Assert.Equal(fresh.Version, (await one.ReadAsync(Ct))!.Version);
    }

    [Fact]
    public async Task OnlyOneConcurrentReplacementAndCredentialUpdateCanWin()
    {
        var one = Open();
        var two = Open(replica: true);
        var a = await Pending(one);
        var b = await Pending(two);
        var commits = await Task.WhenAll(a.CommitAsync(Tokens("a"), [], null, Ct), b.CommitAsync(Tokens("b"), [], null, Ct));
        Assert.Single(commits, success => success);
        Assert.False(await a.CommitAsync(Tokens(), [], null, Ct));
        var version = (await one.ReadAsync(Ct))!.Version;
        var writes = await Task.WhenAll(one.UpdateAsync(version, Tokens("1"), Ct), two.UpdateAsync(version, Tokens("2"), Ct));
        Assert.Single(writes, success => success);
        Assert.Equal(writes[0] ? "seeded-access-1" : "seeded-access-2", (await two.ReadAsync(Ct))!.Access(Now));
    }

    [Fact]
    public async Task TransactionLifetimeAndBackendExpiryFenceOutstandingCallbacks()
    {
        var grant = Open();
        var pending = await Pending(grant);
        var state = await grant.BeginAsync("browser", "verifier", Ct);
        var direct = await Open(user with { ExpiresAt = Now.AddMinutes(2) }).BeginAsync("browser", "v", Ct);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(await grant.TakeAsync("browser", direct, Ct));
        clock.Advance(TimeSpan.FromMinutes(8));
        Assert.Null(await grant.TakeAsync("browser", state, Ct));
        Assert.False(await pending.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await (await Pending(grant)).CommitAsync(new BackendTokens("missing", default), [], null, Ct));
        var original = await Connect(grant);
        var claim = await Pending(grant);
        var key = Assert.Single(Keys());
        Assert.True(await Db.KeyExpireAsync(key, TimeSpan.FromMilliseconds(10)));
        await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        Assert.Null(await grant.ReadAsync(Ct));
        Assert.False(await claim.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await grant.UpdateAsync(original.Version, Tokens(), Ct));
    }

    [Fact]
    public async Task SwappedTamperedOrEvictedRecordsNeverReleaseCredentials()
    {
        var alpha = Open();
        var beta = Open(backend: "beta");
        var before = await Connect(alpha);
        var key = Assert.Single(Keys());
        await Connect(beta, "beta");
        var other = Assert.Single(Keys(), k => k != key);
        var original = await Db.HashGetAsync(key, "grant");
        await Db.HashSetAsync(key, "grant", await Db.HashGetAsync(other, "grant"));
        await Assert.ThrowsAsync<GrantStoreException>(() => alpha.ReadAsync(Ct));
        await Db.HashSetAsync(key, "grant", "seeded-corrupt");
        await Assert.ThrowsAsync<GrantStoreException>(() => alpha.ReadAsync(Ct));
        await Db.HashSetAsync(key, "grant", original);
        var ownerField = Assert.Single(await Db.HashKeysAsync(key), f => f != "grant");
        Assert.True(await Open(OtherClient).ApproveAsync(before.Generation, Ct));
        var target = Assert.Single(await Db.HashKeysAsync(key), f => f != "grant" && f != ownerField);
        await Db.HashSetAsync(key, target, await Db.HashGetAsync(key, ownerField));
        await Assert.ThrowsAsync<GrantStoreException>(() => Open(OtherClient).ReadAsync(Ct));
        var pending = await Pending(alpha);
        Assert.True(await Db.KeyDeleteAsync(key));
        Assert.Null(await alpha.ReadAsync(Ct));
        Assert.False(await pending.CommitAsync(Tokens(), [], null, Ct));
        Assert.False(await alpha.UpdateAsync(before.Version, Tokens(), Ct));
        Assert.Equal("seeded-access-beta", (await beta.ReadAsync(Ct))!.Access(Now));
    }

    [Fact]
    public async Task RotatedTrustOrDestinationCannotReadOldCredentialsOrRedeemState()
    {
        await Connect(Open());
        var state = await Open().BeginAsync("browser", "seeded-pkce", Ct);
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
            await Assert.ThrowsAsync<GrantStoreException>(() => changed.ReadAsync(Ct));
            await Assert.ThrowsAsync<GrantStoreException>(() => changed.TakeAsync("browser", state, Ct));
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
        string state;
        var grant = Open();
        try
        {
            Console.SetOut(capture);
            using var telemetry = new PortalTelemetry(receiver.Endpoint);
            using var request = telemetry.Request(null);
            request.Routed(graph.Load().Portals["east.example.org"]);
            await Connect(grant);
            state = await grant.BeginAsync("seeded-browser", "seeded-verifier", Ct);
            var key = Assert.Single(Keys());
            var fields = await Db.HashGetAllAsync(key);
            Assert.Equal(3, fields.Length);
            var stored = key.ToString() + string.Join("", fields.Select(f => f.Name.ToString() + Encoding.UTF8.GetString((byte[])f.Value!)));
            foreach (var secret in new[] { state, "seeded-", "issues.read", user.Identity.ObjectId.ToString(), user.ClientKey })
                Assert.DoesNotContain(secret, stored);

            await redis.StopAsync(Ct);
            var error = await Assert.ThrowsAsync<GrantStoreException>(() => grant.ReadAsync(Ct));
            Assert.Null(error.InnerException);
            request.Complete(Outcome.Unavailable);
        }
        finally
        {
            Console.SetOut(output);
        }

        Assert.Contains("Redis", receiver.Raw);
        Assert.Contains("Unavailable", receiver.Raw);
        foreach (var secret in new[] { state, "seeded-", user.Identity.ObjectId.ToString(), user.ClientKey, "grants:v1:" })
            Assert.DoesNotContain(secret, capture + receiver.Raw);
    }
}

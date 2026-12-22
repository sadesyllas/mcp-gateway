using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private readonly CallerContext grantCaller = new(new("public", false, Guid.Parse(Tenant), Guid.NewGuid()),
        Guid.Parse(Api), Guid.Parse(Proxy), Client, DateTimeOffset.UtcNow.AddMinutes(20), ["mcp.access"],
        ["Engineer"], [Guid.Parse("22222222-2222-4222-8222-222222222222")]);

    private IBackendGrant Grant(WebApplication portal) =>
        portal.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "issues", grantCaller);

    private void EnableGrants() => graph.Edit("portals/cloudflare-mcp", p => p["backends"] = ExampleGraph.Mappings("issues"));

    [Fact]
    public async Task BackendOAuthReplicasShareProtectedRegistrationAndFenceConsent()
    {
        EnableGrants();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        var left = a.Services.GetRequiredService<IBackendRegistrationStore>();
        var right = b.Services.GetRequiredService<IBackendRegistrationStore>();
        var portal = graph.Load().Portals[Host];
        var key = Configuration.BackendReturn.Key(portal, portal.Backends.Single());
        var id = await left.GetOrRegisterAsync(key, "metadata", null, async ct =>
        {
            await Assert.ThrowsAsync<GrantStoreException>(() =>
                right.GetOrRegisterAsync(key, "metadata", null, _ => throw new InvalidOperationException(), ct));
            return "seeded-client-id";
        }, Ct);
        Assert.Equal("seeded-client-id", id.ClientId);
        Assert.Equal(id, await right.GetOrRegisterAsync(key, "metadata", null, _ => throw new InvalidOperationException(), Ct));
        Assert.DoesNotContain("seeded", (string)(await Sql("""SELECT "Payload" FROM backend_auth.registrations"""))!);
        var state = await Grant(a).BeginIfCurrentAsync(null, id, "browser", "seeded-verifier", Ct);
        Assert.NotNull(state);
        var login = await Grant(b).TakeAsync("browser", state, Ct);
        Assert.NotNull(login);
        Assert.True(await login.CommitAsync(new BackendTokens("seeded-access", DateTimeOffset.UtcNow.AddMinutes(2), registration: id),
            ["issues.read"], null, Ct));
        Assert.Null(await Grant(a).BeginIfCurrentAsync(null, id, "browser", "seeded-verifier", Ct));
    }

    [Fact]
    public async Task GrantStorageUsesExistingMountsAndReadinessChecksOnlyRequiredStores()
    {
        Assert.Null(one.Services.GetService<IGrantStore>());
        await Sql("ALTER TABLE backend_auth.named_grants RENAME TO inaccessible");
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/health/ready", Ct)).StatusCode);
        await Sql("ALTER TABLE backend_auth.inaccessible RENAME TO named_grants");
        EnableGrants();
        Assert.Equal(0, await Program.Main(["--validate", .. graph.Arguments]));
        await using var portal = await StartAsync(graph, provider);
        using var http = Http(portal);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/ready", Ct)).StatusCode);
        await Sql("ALTER TABLE backend_auth.named_grants RENAME TO inaccessible");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health/ready", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live", Ct)).StatusCode);
        await DisableDatabaseAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health/ready", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live", Ct)).StatusCode);
    }

    [Fact]
    public async Task GrantMigrationPreservesSessionsAndReplicasShareProtectedKeysAcrossRotation()
    {
        var token = await Redeem(first, await Code());
        var previousKeys = one.Services.GetRequiredService<IKeyManager>().GetAllKeys();
        Assert.NotEmpty(previousKeys);
        EnableGrants();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        using var http = Http(a);
        await List(http, token, HttpStatusCode.OK);
        var keys = a.Services.GetRequiredService<IKeyManager>();
        Assert.All(previousKeys, old => Assert.Contains(keys.GetAllKeys(), k => k.KeyId == old.KeyId));
        var state = await Grant(a).BeginAsync("browser", "seeded-pkce", Ct);
        Assert.NotNull(state);
        var pending = await Grant(b).TakeAsync("browser", state, Ct);
        Assert.NotNull(pending);
        Assert.True(await pending.CommitAsync(new BackendTokens("seeded-access", DateTimeOffset.UtcNow.AddHours(1), "seeded-refresh"),
            ["issues.read"], "test", Ct));
        var before = (await Grant(a).ReadAsync(Ct))!;
        var now = DateTimeOffset.UtcNow;
        var rotated = keys.CreateNewKey(now, now.AddDays(90));
        await using var restarted = await StartAsync(graph, provider);
        Assert.Contains(restarted.Services.GetRequiredService<IKeyManager>().GetAllKeys(), k => k.KeyId == rotated.KeyId);
        var after = (await Grant(restarted).ReadAsync(Ct))!;
        Assert.Equal("seeded-access", after.Access(now));
        Assert.Equal(before.Deadline, after.Deadline);
        var lease = await Grant(restarted).TryLeaseAsync(after.Version, TimeSpan.FromMinutes(1), Ct);
        Assert.NotNull(lease);
        Assert.True(await lease.CommitAsync(new BackendTokens("seeded-next", now.AddMinutes(20)), Ct));
        await using var another = await StartAsync(graph, provider);
        Assert.Equal("seeded-next", (await Grant(another).ReadAsync(Ct))!.Access(now));
        Assert.True(await Grant(another).RemoveAsync(after.Generation, Ct));
        Assert.Null(await Grant(a).ReadAsync(Ct));
    }

    [Fact]
    public async Task GrantRecoveryPurgesAStaleBackupBeforeReopening()
    {
        var token = await Redeem(first, await Code());
        var code = await Code();
        EnableGrants();
        var clock = new RefreshClock();
        await using var a = await StartAsync(graph, provider, time: clock);
        var other = grantCaller with { Identity = grantCaller.Identity with { ObjectId = Guid.NewGuid() } };
        IBackendGrant Expiring(WebApplication replica) =>
            replica.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "issues", other);
        var shortGrant = Expiring(a);
        var begin = await shortGrant.BeginAsync("browser", "seeded-verifier", Ct);
        var shortLogin = await shortGrant.TakeAsync("browser", begin!, Ct);
        Assert.True(await shortLogin!.CommitAsync(new BackendTokens("seeded-short", clock.GetUtcNow().AddSeconds(30)),
            ["issues.read"], "test", Ct));
        Assert.NotNull(await shortGrant.ReadAsync(Ct));
        var grant = Grant(a);
        var login = await grant.BeginAsync("browser", "seeded-verifier", Ct);
        Assert.NotNull(login);
        var claim = await grant.TakeAsync("browser", login, Ct);
        Assert.NotNull(claim);
        Assert.True(await claim.CommitAsync(new BackendTokens("seeded-access", DateTimeOffset.UtcNow.AddHours(1), "seeded-refresh"),
            ["issues.read"], "test", Ct));
        var record = (await grant.ReadAsync(Ct))!;
        Assert.NotNull(await grant.TryLeaseAsync(record.Version, TimeSpan.FromMinutes(1), Ct));
        var state = await grant.BeginAsync("browser", "seeded-verifier", Ct);
        Assert.NotNull(state);
        await a.Services.GetRequiredService<IBackendRegistrationStore>().GetOrRegisterAsync("bound", "metadata", null,
            _ => Task.FromResult("seeded-public-id"), Ct);
        await database.BackupAsync(db.Database, Ct);

        await using var b = await StartAsync(graph, provider);
        using var left = Http(a);
        using var right = Http(b);
        using var revoked = await Revoke(left, token);
        await List(left, token, HttpStatusCode.Unauthorized);
        await List(right, token, HttpStatusCode.Unauthorized);
        Assert.NotNull(await grant.TakeAsync("browser", state, Ct));
        Assert.True(await grant.RemoveAsync(record.Generation, Ct));
        clock.Advance(31);
        Assert.Null(await shortGrant.ReadAsync(Ct));
        await Task.WhenAll(a.StopAsync(Ct), b.StopAsync(Ct));
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        await DisableDatabaseAsync();
        Assert.Equal(1, await Program.Main(["--cleanup-apply", config.Fingerprint, preview.Receipt, .. graph.Arguments]));

        // Restore into a different database, with no portal attached until invalidation succeeds.
        var restored = await database.RestoreAsync(db.Database, Ct);
        await using var isolated = new NpgsqlConnection(restored);
        await isolated.OpenAsync(Ct);
        await using var check = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Status" = 'valid' AND "Type" LIKE '%access_token')
                AND EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Status" = 'valid' AND "Type" LIKE '%authorization_code')
                AND EXISTS (SELECT FROM backend_auth.registrations)
                AND (SELECT count(*) FROM backend_auth.named_grants) = 2
                AND EXISTS (SELECT FROM backend_auth.logins)
            """, isolated);
        Assert.Equal(true, await check.ExecuteScalarAsync(Ct));
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "invalidate-restored-state.sql"));
        await using var purge = new NpgsqlCommand(script, isolated);
        Assert.Equal(true, await purge.ExecuteScalarAsync(Ct));
        File.WriteAllText(Path.Combine(graph.Secrets, "oauth_database"), restored);
        Assert.Equal(1, await Program.Main(["--cleanup-apply", config.Fingerprint, preview.Receipt, .. graph.Arguments]));
        await using var reopened = await StartAsync(graph, provider);
        Assert.Equal("fresh", (await reopened.Services.GetRequiredService<IBackendRegistrationStore>()
            .GetOrRegisterAsync("bound", "metadata", null, _ => Task.FromResult("fresh"), Ct)).ClientId);
        using var http = Http(reopened);
        await List(http, token, HttpStatusCode.Unauthorized);
        using var rejected = await http.PostAsync("/token", new FormUrlEncodedContent(Redemption(code, Client)), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Null(await Grant(reopened).ReadAsync(Ct));
        Assert.Null(await Grant(reopened).TakeAsync("browser", state, Ct));
        Assert.Null(await Expiring(reopened).ReadAsync(Ct));
        await using var peer = await StartAsync(graph, provider);
        using var otherClient = Http(peer);
        await List(otherClient, token, HttpStatusCode.Unauthorized);
        Assert.Null(await Grant(peer).ReadAsync(Ct));
        Assert.Null(await Grant(peer).TakeAsync("browser", state, Ct));
        Assert.Null(await Expiring(peer).ReadAsync(Ct));
        NpgsqlConnection.ClearPool(isolated);
    }
}

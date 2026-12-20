using MCPGateway.Grants;
using MCPGateway.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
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
}

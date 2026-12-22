using System.Text.Json;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using MCPGateway.Grants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task ChoiceUpgradeResumesWithBothFixedNamesAndDiscoversTheLastDetachedName()
    {
        await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        SharedGraph();
        graph.Edit("backends/alpha", b => b["tools"]!["allow"] = new JsonArray("search", "read"));
        const string portal = "cloudflare-mcp";
        MapSearch("""[{"name":"alpha"},{"name":"alpha","connection":"archive","tools":{"allow":["search"]}}]""");
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"name":"alpha","connection":"default"}]"""));
        var path = Path.Combine(graph.Secrets, "oauth_database");
        await using var old = new GrantDatabase(GrantDatabase.Options(File.ReadAllText(path)));
        var migrator = old.GetService<IMigrator>();
        const string retention = "20261220123622_Retention";
        var user = SearchCaller(null);
        var snapshots = new Dictionary<string, GrantSnapshot>();
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            foreach (var name in new[] { "default", "archive" })
            {
                var grant = store.Open(portal, "alpha", user, name);
                await Replace(grant);
                snapshots[name] = (await grant.ReadAsync(Ct))!;
            }
            var west = store.Open("west", "alpha", user);
            Assert.True(await west.ApproveAsync(snapshots["default"].Generation, Ct));

            // Populate an actual retention-era database. The old serialized grant
            // ended at Registration. Its permissions and mapping keys are unchanged.
            var rows = await old.Grants.AsNoTracking().ToArrayAsync(Ct);
            var ring = app.Services.GetRequiredService<IDataProtectionProvider>();
            foreach (var row in rows)
            {
                var protector = PostgresGrantStore.Protector(ring, row.Owner, row.Binding).CreateProtector("grant");
                var record = JsonNode.Parse(protector.Unprotect(row.Payload))!.AsObject();
                foreach (var property in new[] { "Connection", "Created", "Preferences", "Tenant" })
                    Assert.True(record.Remove(property));
                row.Payload = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(record));
            }
            await app.StopAsync(Ct);
            // Keep the synthetic OAuth schema and its protection keys untouched.
            await old.Database.ExecuteSqlRawAsync("ALTER SCHEMA backend_auth RENAME TO fixture", Ct);
            await migrator.MigrateAsync(retention, Ct);
            await old.Database.ExecuteSqlRawAsync("""
                INSERT INTO backend_auth.named_mappings ("Id","Revision") SELECT "Id","Revision" FROM fixture.named_mappings;
                UPDATE backend_auth.deployment SET accepted = (SELECT accepted FROM fixture.deployment);
                """, Ct);
            foreach (var row in rows)
                await old.Database.ExecuteSqlAsync($"""
                    INSERT INTO backend_auth.named_grants ("Owner","Binding","Revision","ExpiresAt","Payload","Permissions")
                    VALUES ({row.Owner},{row.Binding},{row.Revision},{row.ExpiresAt},{row.Payload},{row.Permissions})
                    """, Ct);
        }

        // Interrupt after the new columns are staged, before migration history
        // is committed. A fresh replica must be able to resume unchanged.
        await old.Database.ExecuteSqlRawAsync("""CREATE TABLE backend_auth."IX_logins_Previous" (conflict integer)""", Ct);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => migrator.MigrateAsync(cancellationToken: Ct));
        Assert.Equal(retention, (await old.Database.GetAppliedMigrationsAsync(Ct)).Last());
        Assert.False(await old.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM information_schema.columns WHERE table_schema='backend_auth'
                AND table_name='named_grants' AND column_name='Directory') AS "Value"
            """).SingleAsync(Ct));
        await old.Database.ExecuteSqlRawAsync("""DROP TABLE backend_auth."IX_logins_Previous" """, Ct);
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read") };
        await target.StartAsync();
        await using (var upgraded = await StartAsync(graph, provider))
        {
            Assert.Equal("20261221184542_UserChoices", (await old.Database.GetAppliedMigrationsAsync(Ct)).Last());
            var store = upgraded.Services.GetRequiredService<IGrantStore>();
            foreach (var (name, before) in snapshots)
            {
                var retained = (await store.Open(portal, "alpha", user, name).ReadAsync(Ct))!;
                Assert.True(retained.Approved);
                Assert.Equal(before.Approval, retained.Approval);
                Assert.Equal(before.Generation, retained.Generation);
                Assert.Equal(before.Deadline, retained.Deadline);
                Assert.Equal(before.StoredUntil, retained.StoredUntil);
            }
            Assert.True((await store.Open("west", "alpha", user).ReadAsync(Ct))!.Approved);
            target.Attach(upgraded, "alpha");
            using var http = Http(upgraded);
            var tools = (await WireBackend.SendAsync(http, direct))["result"]!["tools"]!.AsArray();
            Assert.Equal(["a__read", "a__search", "archive_a__search"], tools.Select(t => (string)t!["name"]!).Order());
        }

        MapSearch("""[{"name":"alpha"},{"name":"alpha","connection":{"mode":"selectable","id":"archive","names":["archive"]},"tools":{"allow":["search"]}}]""");
        Assert.Equal(0L, (await PublishAsync(graph))["retiredGrants"]);
        await using var changed = await StartAsync(graph, provider);
        target.Attach(changed, "alpha");
        using var client = Http(changed);
        var grants = changed.Services.GetRequiredService<IGrantStore>();
        var choices = await grants.ChoicesAsync(portal, "alpha", user, ":archive", Ct);
        Assert.Null(choices.Current.Name);
        Assert.Equal(["archive"], choices.Available);
        var archive = grants.Open(portal, "alpha", user, "archive", choices.Current);
        Assert.False((await archive.InspectAsync(Ct))!.Grant!.Approved);
        var visible = (await WireBackend.SendAsync(client, direct))["result"]!["tools"]!.AsArray();
        Assert.Equal(["a__read", "a__search"], visible.Select(t => (string)t!["name"]!).Order());
        Assert.True(await archive.ApproveAsync(snapshots["archive"].Generation, Ct));
        var chosen = (await grants.ChoicesAsync(portal, "alpha", user, ":archive", Ct)).Current;
        var approved = (await grants.Open(portal, "alpha", user, "archive", chosen).ReadAsync(Ct))!;
        Assert.NotEqual(snapshots["archive"].Approval, approved.Approval);
        Assert.Equal(snapshots["archive"].StoredUntil, approved.StoredUntil);
        Assert.NotNull((await Call(client, direct, name: "archive_a__search"))["result"]);
    }
}

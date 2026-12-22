using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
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
    // Captured from 4afe6db using SharedGraph with the same explicit engineering
    // callers and alpha/workspace prefixes a and work_a. A tag change alone
    // misses the old override. These keys also bind the policy and tool list.
    private const string PreviousBase = "4F5E1C040A548009706D648D71098E28D58275FC1108DE12A4B78F41AC882C7D";
    private const string PreviousWork = "DB8D741EFD69ED5E87C4A30B335AFA9F8DF4B9B57285EC9C49A86018FD3C7759";
    private const string PreviousOffice = "75D781083D6B0FA3AC0B2A6DA4CEBDCFAF74608F8BDF1BDF0B9D402EB1B5905B";

    private async Task SealPreviousChoiceAsync(string key, Guid office = default)
    {
        // Keep the populated grants, permissions, sessions and pending work.
        await using var old = new GrantDatabase(GrantDatabase.Options(File.ReadAllText(Path.Combine(graph.Secrets, "oauth_database"))));
        Assert.Equal(office == default ? 2 : 3, await old.Database.ExecuteSqlAsync($"""
            UPDATE backend_auth.named_mappings
            SET "Id" = CASE WHEN "Revision" = {office} THEN 'mapping:' || {PreviousOffice}
                            WHEN "Id" LIKE 'selectable:%' THEN 'mapping:' || {key}
                            ELSE replace("Id", 'selection-wizard:', 'portal:') END
            WHERE "Id" LIKE 'selectable:%' OR "Id" LIKE 'selection-wizard:%'
            """, Ct));
        var seal = MappingRevisions.Seal(await old.Mappings.ToDictionaryAsync(m => m.Id, m => m.Revision, Ct));
        await old.Database.ExecuteSqlAsync($"UPDATE backend_auth.deployment SET accepted = {seal}", Ct);
    }

    [Fact]
    public async Task ChoiceUpgradeResolvesCaseConflictsPerOwnerWithoutOrderOrFallback()
    {
        SharedGraph();
        const string portal = "cloudflare-mcp";
        MapSearch("""
            [{"name":"alpha","connection":{"mode":"selectable","id":"workspace","allNames":true,"allowCreate":true}},
             {"name":"alpha","connection":{"mode":"selectable","id":"office","allNames":true,"allowCreate":true}}]
            """);
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 2);
        var user = SearchCaller();
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        Guid office;
        await using (var app = await StartAsync(graph, provider))
        {
            var config = app.Services.GetRequiredService<PortalConfiguration>();
            office = app.Services.GetRequiredService<MappingRevisions>().Assignment(portal, "alpha", ":office");
            // Before derived prefixes, workspace exposed work_a and office
            // exposed a. Seed their independently selectable case variants.
            async Task Seed(string mapping, CallerContext caller, string name)
            {
                var previous = config with
                {
                    Portals = config.Portals.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.Id != portal
                        ? pair.Value
                        : pair.Value with { Backends = [pair.Value.Backends.Single(b => b.Connection == mapping)] })
                };
                var store = ActivatorUtilities.CreateInstance<PostgresGrantStore>(app.Services, previous);
                var prior = await store.ChoicesAsync(portal, "alpha", caller, mapping, Ct);
                await Replace(store.Open(portal, "alpha", caller, name, prior.Current with { Creating = true }));
            }
            await Seed(":office", user, "WORK");
            await Seed(":workspace", user, "work");
            await Seed(":workspace", other, "home");
            await Seed(":office", other, "HOME");
        }

        await SealPreviousChoiceAsync(PreviousWork, office);
        var intended = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(intended, graph.Secrets, intended.Fingerprint, null, Ct);
        foreach (var counts in new[] { preview.Counts, await PublishAsync(graph) })
        {
            Assert.Equal(3, counts["removedSelections"]);
            Assert.Equal(3, counts["removedPermissions"]);
            Assert.Equal(0, counts["retiredGrants"]);
        }
        var repeated = await PublishAsync(graph);
        Assert.Equal(0, repeated["removedSelections"]);
        Assert.Equal(0, repeated["removedPermissions"]);
        await using var ready = await StartAsync(graph, provider);
        var grants = ready.Services.GetRequiredService<IGrantStore>();
        var kept = (await grants.ChoicesAsync(portal, "alpha", user, ":workspace", Ct)).Current;
        Assert.Equal("work", kept.Name);
        Assert.True((await grants.Open(portal, "alpha", user, "work", kept).ReadAsync(Ct))!.Approved);
        Assert.Null((await grants.ChoicesAsync(portal, "alpha", user, ":office", Ct)).Current.Name);
        foreach (var mapping in new[] { ":workspace", ":office" })
        {
            var choices = await grants.ChoicesAsync(portal, "alpha", other, mapping, Ct);
            Assert.Null(choices.Current.Name);
            Assert.Equal(["HOME", "home"], choices.Available);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChoiceUpgradePreservesEquivalentExplicitPrefixOnlyForItsMatchingSelection(bool allNames)
    {
        var bearer = await Redeem(first, await Code());
        SharedGraph();
        const string portal = "cloudflare-mcp";
        MapSearch(allNames
            ? """[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","allNames":true,"allowCreate":true}}]"""
            : """[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","names":["work"],"allowCreate":true}}]""");
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 2);
        var user = SearchCaller();
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        Task<ConnectionChoices> Current(IGrantStore store, CallerContext caller) =>
            store.ChoicesAsync(portal, "alpha", caller, ":workspace", Ct);
        GrantSnapshot live;
        ConnectionChoices.Preference selected;
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            await Replace(store.Open(portal, "alpha", user, "work", (await Current(store, user)).Current with { Creating = true }));
            selected = (await Current(store, user)).Current;
            live = (await store.Open(portal, "alpha", user, "work", selected).ReadAsync(Ct))!;
            Assert.True(live.Approved);
            if (allNames)
            {
                await Replace(store.Open("west", "alpha", other));
                var original = store.Open(portal, "alpha", other, "default", (await Current(store, other)).Current);
                Assert.True(await original.ApproveAsync((await original.InspectAsync(Ct))!.Grant!.Generation, Ct));
            }
        }
        await SealPreviousChoiceAsync(PreviousWork);
        var config = graph.Load();
        var preview = await Program.MaintainDatabaseAsync(config, graph.Secrets, config.Fingerprint, null, Ct);
        var changes = await PublishAsync(graph);
        foreach (var counts in new[] { preview.Counts, changes })
        {
            Assert.Equal(0, counts["removedSelections"]);
            Assert.Equal(allNames ? 1 : 0, counts["removedPermissions"]);
            Assert.Equal(0, counts["retiredGrants"]);
        }

        await using var target = new WireBackend();
        await target.StartAsync();
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var current = (await Current(store, user)).Current;
            Assert.Equal(("work", selected.Stamp), (current.Name, current.Stamp));
            var work = (await store.Open(portal, "alpha", user, "work", current).ReadAsync(Ct))!;
            Assert.Equal((live.Approval, live.Generation, live.StoredUntil, live.Deadline),
                (work.Approval, work.Generation, work.StoredUntil, work.Deadline));
            if (allNames)
            {
                var changed = (await Current(store, other)).Current;
                Assert.Equal("default", changed.Name);
                Assert.False((await store.Open(portal, "alpha", other, "default", changed).ReadAsync(Ct))!.Approved);
                Assert.True((await store.Open("west", "alpha", other).ReadAsync(Ct))!.Approved);
            }
            target.Attach(app, "alpha");
            using var http = Http(app);
            var tools = (await WireBackend.SendAsync(http, bearer))["result"]!["tools"]!.AsArray();
            Assert.Equal("work_a__search", (string)Assert.Single(tools)!["name"]!);
            Assert.NotNull((await Call(http, bearer, name: "work_a__search"))["result"]);
            Assert.Single(target.Calls);
        }

        foreach (var code in new[] { "renamed", "a" })
        {
            graph.Edit("backends/alpha", b => b["code"] = code);
            await using var app = await StartAsync(graph, provider);
            target.Attach(app, "alpha");
            using var http = Http(app);
            Assert.Empty((await WireBackend.SendAsync(http, bearer))["result"]!["tools"]!.AsArray());
            Assert.NotNull((await Call(http, bearer, name: "work_a__search"))["error"]);
            Assert.Single(target.Calls);
        }
    }

    [Fact]
    public async Task ChoiceUpgradeRetiresOnlyChangedLegacyPrefixesAndPendingWork()
    {
        var bearer = await Redeem(first, await Code());
        SharedGraph();
        const string portal = "cloudflare-mcp";
        MapSearch("""[{"name":"alpha","connection":{"mode":"selectable","id":"workspace","allNames":true,"allowCreate":true}}]""");
        graph.Edit("backends/alpha", b => b["maxUserConnections"] = 2);
        var user = SearchCaller();
        var other = user with { Identity = user.Identity with { ObjectId = Guid.NewGuid() } };
        Task<ConnectionChoices> Current(IGrantStore store, CallerContext caller) =>
            store.ChoicesAsync(portal, "alpha", caller, ":workspace", Ct);
        GrantSnapshot live;
        GrantSnapshot unchanged;
        JsonNode pending;
        (string Cookies, string Csrf) form;
        await using var target = new WireBackend { Reply = AskOnce };
        await target.StartAsync();
        await using (var app = await StartAsync(graph, provider))
        {
            target.Attach(app, "alpha");
            using var http = Http(app);
            var store = app.Services.GetRequiredService<IGrantStore>();
            await Replace(store.Open(portal, "alpha", user, "work", (await Current(store, user)).Current with { Creating = true }));
            var work = store.Open(portal, "alpha", user, "work", (await Current(store, user)).Current);
            live = (await work.ReadAsync(Ct))!;
            await Replace(store.Open("west", "alpha", other));
            var original = store.Open(portal, "alpha", other, "default", (await Current(store, other)).Current);
            Assert.True(await original.ApproveAsync((await original.InspectAsync(Ct))!.Grant!.Generation, Ct));
            unchanged = (await store.Open(portal, "alpha", other, "default", (await Current(store, other)).Current).ReadAsync(Ct))!;
            pending = (await Call(http, bearer, name: "work_a__search"))["result"]!;
            Assert.NotNull(pending?["requestState"]);
            var start = await Begin(http, provider, Client);
            using var page = await Send(http, start.Path, start.Cookies);
            var picker = await page.Content.ReadAsStringAsync(Ct);
            Assert.Contains("choose:work", picker);
            form = (Cookies(page), Field(picker));
            Assert.NotNull(await work.BeginAsync("b", "v", Ct));
        }

        await SealPreviousChoiceAsync(PreviousBase);
        await using (var stale = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.StartAsync(Ct));
        var changes = await PublishAsync(graph);
        Assert.Equal(1, changes["removedPermissions"]);
        Assert.Equal(1, changes["obsoleteLogins"]);
        Assert.True(changes["obsoleteInteractions"] > 0);
        Assert.Equal(0, changes["retiredGrants"]);

        foreach (var cap in new[] { 2, 1, 2 })
        {
            graph.Edit("backends/alpha", b => b["maxUserConnections"] = cap);
            await using var app = await StartAsync(graph, provider);
            target.Attach(app, "alpha");
            using var http = Http(app);
            var store = app.Services.GetRequiredService<IGrantStore>();
            var work = store.Open(portal, "alpha", user, "work", (await Current(store, user)).Current);
            var current = (await work.ReadAsync(Ct))!;
            Assert.Equal((live.Generation, live.StoredUntil, live.Deadline), (current.Generation, current.StoredUntil, current.Deadline));
            Assert.False(current.Approved);
            Assert.Equal(unchanged.Approval, (await store.Open(portal, "alpha", other, "default",
                (await Current(store, other)).Current).ReadAsync(Ct))!.Approval);
            Assert.True((await store.Open("west", "alpha", other).ReadAsync(Ct))!.Approved);
            using var stale = await Choose(http, form, "choose:work");
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, stale.StatusCode);
            Assert.Empty((await WireBackend.SendAsync(http, bearer))["result"]!["tools"]!.AsArray());
        }
        await using var ready = await StartAsync(graph, provider);
        target.Attach(ready, "alpha");
        using var client = Http(ready);
        var grants = ready.Services.GetRequiredService<IGrantStore>();
        var fresh = grants.Open(portal, "alpha", user, "work", (await Current(grants, user)).Current);
        Assert.True(await fresh.ApproveAsync(live.Generation, Ct));
        Assert.NotEqual(live.Approval, (await fresh.ReadAsync(Ct))!.Approval);
        Assert.NotNull((await Call(client, bearer, pending, 2, name: "work_a__search"))["error"]);
        Assert.NotNull((await Call(client, bearer, name: "a__search"))["error"]);
        Assert.Single(target.Calls);
    }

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

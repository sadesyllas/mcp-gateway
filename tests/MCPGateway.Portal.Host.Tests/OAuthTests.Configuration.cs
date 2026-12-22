using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task ReauthoringPreservesEquivalentGrantsAndDeadlinesWhileSharedEditsRetireBothAssignments()
    {
        SharedGraph();
        MapSearch("""[{"name":"alpha"}]""");
        var user = SearchCaller(null);
        GrantSnapshot live;
        await using (var app = await StartAsync(graph, provider))
        {
            var store = app.Services.GetRequiredService<IGrantStore>();
            var grant = store.Open("west", "alpha", user);
            await Replace(grant);
            live = (await grant.ReadAsync(Ct))!;
            Assert.True(await store.Open("cloudflare-mcp", "alpha", user).ApproveAsync(live.Generation, Ct));
        }
        graph.Edit("backends/alpha", b =>
        {
            var profile = b["auth"]!.DeepClone().AsObject();
            profile.Remove("registration");
            graph.Write("auth/shared", profile);
            b["auth"] = "shared";
        });
        foreach (var stage in new[] { "equivalent", "changed", "rollback" })
        {
            if (stage != "equivalent")
                graph.Edit("auth/shared", profile => profile["scopes"] =
                    new JsonArray(stage == "changed" ? "issues.write" : "issues.read"));
            await using var app = await StartAsync(graph, provider);
            var store = app.Services.GetRequiredService<IGrantStore>();
            foreach (var portal in new[] { "west", "cloudflare-mcp" })
            {
                var current = await store.Open(portal, "alpha", user).ReadAsync(Ct);
                if (stage == "equivalent")
                {
                    Assert.True(current!.Approved);
                    Assert.Equal((live.Generation, live.Deadline, live.StoredUntil),
                        (current.Generation, current.Deadline, current.StoredUntil));
                }
                else
                    Assert.Null(current);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryRefusesAmbiguousOrExternalImplicitIssuer(bool multiple)
    {
        if (multiple)
            CloudflareGraph(true);
        else
            BackendGraph();
        graph.Edit(multiple ? "backends/cloudflare" : "backends/search", b => b["auth"]!.AsObject().Remove("issuer"));
        await using var app = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider
        {
            Cloudflare = multiple,
            Offline = multiple,
            Fault = multiple ? "multiple" : null,
            OnMetadata = _ => throw new InvalidOperationException()
        };
        oauth.Attach(app);
        using var http = Http(app);
        using var result = await Choose(http, await Consent(http, http, backend: oauth), "connect");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Null(result.Headers.Location);
        Assert.Equal(0, oauth.Registrations);
        Assert.Equal(0, oauth.Exchanges);
    }

    [Fact]
    public async Task EngineeringAndPartnersResolveSharedDefinitionsButAuthorizeEveryAssignmentSeparately()
    {
        foreach (var directory in new[] { "policies", "entra", "clients", "portals", "backends" })
            Directory.Delete(Path.Combine(graph.Root, directory), true);
        var shared = Path.Combine(graph.Root, "shared");
        foreach (var file in Directory.EnumerateFiles(shared, "*.json", SearchOption.AllDirectories))
        {
            var target = Path.Combine(graph.Root, Path.GetRelativePath(shared, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }

        // Use the fixture's isolated file mount. The CLI suite runs the original environment variant.
        graph.Edit("entra/corporate", e =>
        {
            var proxy = e["proxy"]!.AsObject();
            proxy.Remove("clientSecretEnv");
            proxy["clientSecretFile"] = "proxy_secret";
        });
        File.WriteAllText(Path.Combine(graph.Secrets, "issues_client_secret"), "seeded-issues");
        var partnerFile = Path.Combine(graph.Root, "portals/partners.json");
        var staged = Path.Combine(graph.Root, "partner.json");
        File.Move(partnerFile, staged);
        const string engineering = "engineering.example.org";
        const string partners = "partners.example.org";
        const string callback = "https://auth.example.org/signin-entra";
        await using var original = await StartAsync(graph, provider);
        Assert.Equal(callback, graph.Load().Portals[engineering].EntraReturn!.AbsoluteUri);
        File.Move(staged, partnerFile);
        var loaded = graph.Load();
        var east = loaded.Portals[engineering];
        var west = loaded.Portals[partners];
        Assert.Equal(callback + "/" + Tenant, east.EntraReturn!.AbsoluteUri);
        Assert.Equal(callback + "/organizations", west.EntraReturn!.AbsoluteUri);
        Assert.Equal("codex", Assert.Single(east.OAuth!.Clients).Key);
        Assert.Equal(Guid.Parse(Api), east.OAuth.Audience);
        Assert.Equal(Guid.Parse(Proxy), Assert.Single(west.Policy.AnyOf.Single().ClientIds));
        var direct = SearchCaller(null) with { Roles = ["Operator", "Partner"] };
        Assert.True(PortalAccess.Evaluate(east, direct).Allowed);
        Assert.False(PortalAccess.Evaluate(east, direct with { Groups = [] }).Allowed);
        Assert.False(PortalAccess.Evaluate(east, direct with { EntraApplicationId = Guid.Parse(OtherApplication) }).Allowed);
        var workload = direct with
        {
            Identity = direct.Identity with { IsApplication = true },
            EntraApplicationId = Guid.Parse("33333333-3333-4333-8333-333333333333"),
            Scopes = [],
            Roles = ["MCP.Invoke"]
        };
        Assert.True(PortalAccess.Evaluate(east, workload).Allowed);
        Assert.False(PortalAccess.Evaluate(west, workload).Allowed);

        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        await using var peer = new WireBackend
        {
            Tools = WireBackend.ToolData("search", "whoami", "docs", "get_issue", "list_issues", "execute")
        };
        await peer.StartAsync();
        foreach (var app in new[] { left, right })
            foreach (var backend in new[] { "cloudflare", "issues" })
                peer.Attach(app, backend);
        var store = left.Services.GetRequiredService<IGrantStore>();
        foreach (var mapping in east.Backends)
            await Replace(store.Open(east.Id, mapping.Id, direct, mapping.Connection));
        using var a = Http(left);
        using var b = Http(right);
        a.DefaultRequestHeaders.Host = engineering;
        b.DefaultRequestHeaders.Host = partners;
        var token = provider.DirectToken(Proxy, "Partner");
        async Task<string[]> ListNames(HttpClient client) =>
            [.. (await WireBackend.SendAsync(client, token))["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!)];
        Assert.Equal(["cf__docs", "cf__search", "cf__whoami", "issues__get_issue", "issues__list_issues", "work_cf__docs"], await ListNames(a));
        Assert.Empty(await ListNames(b));
        foreach (var mapping in west.Backends)
        {
            var grant = store.Open(west.Id, mapping.Id, direct);
            Assert.True(await grant.ApproveAsync((await grant.InspectAsync(Ct))!.Grant!.Generation, Ct));
        }
        Assert.Equal(["cf__docs", "issues__get_issue"], await ListNames(b));
        peer.Messages.Clear();
        Assert.NotNull((await Call(b, token, name: "cf__search"))["error"]);
        Assert.NotNull((await Call(a, token, name: "work_cf__search"))["error"]);
        Assert.Empty(peer.Messages);
        Assert.NotNull((await Call(a, token, name: "work_cf__docs"))["result"]);
        Assert.NotNull((await Call(b, token, name: "issues__get_issue"))["result"]);
        Assert.Equal(["docs", "get_issue"], peer.Calls.Select(m => (string?)m.Body["params"]!["name"]));
    }
}

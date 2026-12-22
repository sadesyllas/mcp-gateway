using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProfileTrafficBindsReplacementScopesAndRotatesOnlyTheConfiguredCredentials(bool environment)
    {
        BackendGraph();
        var oauthVariable = "TEST_OAUTH_" + Guid.NewGuid().ToString("N");
        var headerVariable = "TEST_FIXED_" + Guid.NewGuid().ToString("N");
        var oauthFile = Path.Combine(graph.Secrets, "test_oauth");
        var headerFile = Path.Combine(graph.Secrets, "test_header");
        graph.Edit("backends/search", backend =>
        {
            var profile = backend["auth"]!.DeepClone().AsObject();
            profile.Remove("registration");
            profile["clientId"] = "controlled-client";
            profile[environment ? "clientSecretEnv" : "clientSecretFile"] = environment ? oauthVariable : "test_oauth";
            graph.Write("auth/shared", profile);
            backend["auth"] = "shared";
            var sibling = backend.DeepClone();
            sibling["endpoint"] = IndependentProvider.AlternateResource;
            sibling["code"] = "other";
            sibling["auth"] = JsonNode.Parse("""{"use":"shared","scopes":["tickets.read"]}""");
            graph.Write("backends/tickets", sibling);
        });
        var header = new JsonObject { ["name"] = "Authorization", ["secretEnv"] = headerVariable };
        graph.Write("auth/fixed", new JsonObject { ["mode"] = "headers", ["headers"] = new JsonArray(header) });
        graph.Write("backends/archive", JsonNode.Parse("""
            {"endpoint":"https://archive.example.org/mcp","auth":{"use":"fixed","headers":[{"name":"X-Workspace","value":"archive"}]},"tools":{"allow":["search"]}}
            """)!);
        graph.Write("backends/reference", JsonNode.Parse("""
            {"endpoint":"https://reference.example.org/mcp","auth":{"mode":"headers","headers":[{"name":"Authorization","secretFile":"test_header"}]},"tools":{"allow":["search"]}}
            """)!);
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = ExampleGraph.Mappings("search", "tickets", "archive", "reference"));
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        try
        {
            for (var generation = 1; generation <= 2; generation++)
            {
                var secret = "seeded-oauth-" + generation;
                var fixedEnv = "Bearer seeded-env-" + (environment ? generation : 1);
                var fixedFile = "Bearer seeded-file-" + (environment ? 1 : generation);
                Environment.SetEnvironmentVariable(oauthVariable, environment ? secret : "seeded-unused-env");
                File.WriteAllText(oauthFile, environment ? "seeded-unused-file" : secret);
                Environment.SetEnvironmentVariable(headerVariable, fixedEnv);
                File.WriteAllText(headerFile, fixedFile);
                if (generation == 2)
                {
                    // The document fingerprint excludes secrets. Rotating shared
                    // registration material still requires an offline publication.
                    await using (var stale = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]))
                        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.StartAsync(Ct));
                    var changes = await PublishAsync(graph);
                    Assert.Equal(2, changes["retiredGrants"]);
                    Assert.Equal(2, changes["obsoleteRegistrations"]);
                }
                using var oauth = new IndependentProvider { Method = "client_secret_post", ExpectedSecret = secret };
                await using var target = new WireBackend();
                await target.StartAsync();
                await using var app = await StartAsync(graph, provider, endpoint: receiver.Endpoint);
                foreach (var backend in new[] { "search", "tickets", "archive", "reference" })
                    target.Attach(app, backend);
                oauth.Attach(app);
                using var http = Http(app);
                var review = await Consent(http, http, backend: oauth);
                var store = app.Services.GetRequiredService<IGrantStore>();
                var bearer = "";
                foreach (var id in new[] { "search", "tickets" })
                {
                    oauth.Alternate = id == "tickets";
                    oauth.Access = "seeded-access-" + id;
                    using var redirect = await Choose(http, review, "connect");
                    // Accept checks exact authorization scope, resource, client and PKCE.
                    var callback = new Uri(oauth.Accept(redirect.Headers.Location!));
                    var cookies = Cookies(redirect) + "; " + review.Cookies;
                    using var accepted = await Send(http, callback.PathAndQuery, cookies);
                    using var receipt = await Receipt(http, accepted, cookies);
                    var html = await receipt.Content.ReadAsStringAsync(Ct);
                    Assert.DoesNotContain("seeded-", html);
                    var saved = await store.Open("cloudflare-mcp", id, SearchCaller()).ReadAsync(Ct);
                    Assert.Equal(oauth.ConsentScopes, Assert.Single(saved!.Scopes));
                    if (!oauth.Alternate)
                    {
                        Assert.Contains(IndependentProvider.AlternateResource, html);
                        Assert.Contains("tickets.read", html);
                        review = (cookies + "; " + Cookies(accepted) + "; " + Cookies(receipt), Field(html));
                    }
                    else
                        bearer = await CompleteLogin(http, receipt, cookies);
                }
                Assert.Equal(0, oauth.Registrations);
                Assert.Equal(2, oauth.Exchanges);
                foreach (var code in new[] { "find", "other", "archive", "reference" })
                    Assert.NotNull((await WireBackend.SendAsync(http, bearer, code + "__search"))["result"]);
                Assert.Equal(["search.example.org", "tickets.example.org", "archive.example.org", "reference.example.org"],
                    target.Calls.Select(call => call.Host));
                Assert.All(target.Messages, message =>
                {
                    Assert.Equal(message.Host switch
                    {
                        "search.example.org" => "Bearer seeded-access-search",
                        "tickets.example.org" => "Bearer seeded-access-tickets",
                        "archive.example.org" => fixedEnv,
                        "reference.example.org" => fixedFile,
                        _ => throw new InvalidOperationException()
                    }, message.Headers["Authorization"]);
                    Assert.Equal(message.Host == "archive.example.org" ? "archive" : null, message.Headers.GetValueOrDefault("X-Workspace"));
                    Assert.DoesNotContain("Cookie", message.Headers.Keys);
                    Assert.DoesNotContain("client_secret", message.Body.ToJsonString());
                });
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(oauthVariable, null);
            Environment.SetEnvironmentVariable(headerVariable, null);
        }
        Assert.Contains("BackendOAuth", receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
        Assert.DoesNotContain(oauthVariable, receiver.Raw);
        Assert.DoesNotContain(headerVariable, receiver.Raw);
    }
}

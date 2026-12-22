using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Connections;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private void CloudflareGraph(bool offline)
    {
        File.Copy(Path.Combine(graph.Root, "cloudflare/cloudflare.json"), Path.Combine(graph.Root, "backends/cloudflare.json"));
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = ExampleGraph.Mappings("cloudflare"));
        if (!offline)
            graph.Edit("backends/cloudflare", b => b["auth"]!["scopes"] = new JsonArray("user:read", "account:read"));
    }

    [Theory]
    [InlineData(Client)]
    [InlineData(null)]
    public async Task DiscoveryBindsReviewedIssuerBeforeRegistrationAndRetainsItAcrossConsentAndManagement(string? client)
    {
        await Redeem(first, await Code());
        var direct = provider.AccessToken!;
        CloudflareGraph(true);
        graph.Edit("backends/cloudflare", b => b["auth"]!.AsObject().Remove("issuer"));
        using var oauth = new IndependentProvider { Cloudflare = true, Offline = true, IssuerPath = "/tenant" };
        static void Review(string html)
        {
            Assert.Contains("Trusted origin</dt><dd><bdi>https://mcp.cloudflare.com</bdi>", html);
            Assert.Contains("Sign-in issuer</dt><dd><bdi>https://mcp.cloudflare.com/tenant</bdi>", html);
        }
        await using (var app = await StartAsync(graph, provider))
        {
            oauth.Attach(app);
            using var http = Http(app);
            await WireBackend.SendAsync(http, direct);
            var prior = await Consent(http, http, client, oauth, Review);
            Assert.Equal(0, oauth.Registrations);
            oauth.IssuerPath = "";
            using var changed = await Choose(http, prior, "connect");
            Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
            Assert.Null(changed.Headers.Location);
            Assert.Equal(0, oauth.Registrations);
            Assert.Equal(0, oauth.Exchanges);
            oauth.IssuerPath = "/tenant";
            await WireBackend.SendAsync(http, direct);
            var current = await Consent(http, http, client, oauth, Review);
            using var start = await Choose(http, current, "connect");
            var callback = new Uri(oauth.Accept(start.Headers.Location!));
            var cookies = Cookies(start) + "; " + current.Cookies;
            using var accepted = await Send(http, callback.PathAndQuery, cookies);
            using var result = await Receipt(http, accepted, cookies);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal(1, oauth.Registrations);
            Assert.Equal(1, oauth.Exchanges);
        }
        // Public metadata can change while a saved grant still belongs to
        // its original issuer. Management and reuse must report that issuer.
        oauth.IssuerPath = "";
        oauth.OnMetadata = _ => throw new InvalidOperationException();
        await using var again = await StartAsync(graph, provider);
        oauth.Attach(again);
        using var replica = Http(again);
        Review((await ManageAsync(replica, replica)).Html);
        var reuse = await Consent(replica, replica, client == null ? Client : null, oauth, Review);
        using var approved = await Choose(replica, reuse, "approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal(1, oauth.Exchanges);
        Assert.Equal(1, oauth.Registrations);
    }

    [Theory]
    [InlineData(true, "colon")]
    [InlineData(false, "jwt")]
    [InlineData(false, "opaque")]
    public async Task BackendOAuthCloudflareConsentFiltersListAndDirectCalls(bool offline, string format)
    {
        var access = format switch
        {
            "colon" => "seeded-account:opaque:access",
            "jwt" => "eyJhbGciOiJSUzI1NiJ9.eyJ2ZXIiOiIyLjAifQ.seeded-signature",
            _ => "seeded-opaque/+~@%$!?&=="
        };
        graph.Edit("defaults", d => d["tools"]!["allow"] = new JsonArray("*"));
        CloudflareGraph(offline);
        if (offline)
            graph.Edit("backends/cloudflare", b =>
            {
                b["auth"]!.AsObject().Remove("issuer");
                b["auth"]!.AsObject().Remove("registration");
            });
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using var oauth = new IndependentProvider { Cloudflare = true, Offline = offline, IssuerPath = offline ? "/tenant" : "", Access = access };
        await using var target = new WireBackend
        {
            Tools = WireBackend.ToolData("search", "whoami", "docs", "execute", "future", "Whoami"),
            Reply = (m, _) => m.Method == "tools/call" ?
                """{"content":[{"type":"text","text":"personal-fixture@example.test"}]}""" : null
        };
        await target.StartAsync();
        await using (var left = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        await using (var right = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            foreach (var app in new[] { left, right })
            {
                oauth.Attach(app);
                target.Attach(app, "cloudflare");
            }
            using var a = Http(left);
            using var b = Http(right);
            var callback = await Connect(a, b, oauth);
            using var accepted = await Send(b, callback.Path, callback.Cookies);
            using var result = await Receipt(a, accepted, callback.Cookies);
            var reference = await CompleteLogin(b, result, callback.Cookies);

            foreach (var forbidden in new[] { "cf__execute", "cf__Whoami", "cf__future", "cf__unknown" })
                Assert.NotNull((await WireBackend.SendAsync(b, reference, forbidden, arguments: new()))["error"]);
            Assert.Empty(target.Messages);
            var listing = await WireBackend.SendAsync(a, reference);
            Assert.Equal(["cf__docs", "cf__search", "cf__whoami"],
                listing["result"]!["tools"]!.AsArray().Select(tool => (string?)tool!["name"]));

            var call = await WireBackend.SendAsync(b, reference, "cf__whoami", arguments: new());
            Assert.Contains("personal-fixture", call["result"]!.ToJsonString());
            Assert.Equal("whoami", (string?)Assert.Single(target.Calls).Body["params"]!["name"]);
            Assert.All(target.Messages, m =>
            {
                Assert.Equal("Bearer " + access, m.Headers["Authorization"]);
                Assert.False(m.Headers.ContainsKey("Cookie"));
                Assert.False(m.Headers.ContainsKey("X-Unmapped"));
            });
            Assert.Equal(1, oauth.Registrations);
            Assert.Equal(1, oauth.Exchanges);
        }
        Assert.Contains("BackendOAuth", receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
        Assert.DoesNotContain("personal-fixture", receiver.Raw);
        Assert.DoesNotContain(access, receiver.Raw);
    }

    [Fact]
    public async Task BackendOAuthCloudflareVerifiesIssuerResourceAndRefreshPermissionBeforeRegistration()
    {
        CloudflareGraph(true);
        await using var app = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider { Cloudflare = true, Offline = true };
        oauth.Attach(app);
        using var http = Http(app);
        foreach (var fault in new[] { "missing-list", "missing-offline", "audience" })
        {
            oauth.Fault = fault;
            using var invalid = await Choose(http, await Consent(http, http, backend: oauth), "connect");
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Null(invalid.Headers.Location);
        }
        Assert.Equal(0, oauth.Registrations);
    }

    [Theory]
    [InlineData("scope", "InvalidScope")]
    [InlineData("extra-offline", "InvalidScope")]
    [InlineData("grant-issuer", "InvalidBinding")]
    [InlineData("grant-resource", "InvalidBinding")]
    [InlineData("combined", "InvalidBearer")]
    public async Task BackendOAuthCloudflareRejectsInvalidGrantWithBoundedDiagnostic(string fault, string outcome)
    {
        CloudflareGraph(false);
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using var oauth = new IndependentProvider
        {
            Cloudflare = true,
            Fault = fault,
            Access = fault == "combined" ? "seeded-credential,second" : "seeded-token"
        };
        await using (var app = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            oauth.Attach(app);
            using var http = Http(app);
            var callback = await Connect(http, http, oauth);
            using var rejected = await Send(http, callback.Path, callback.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Null(rejected.Headers.Location);
            Assert.DoesNotContain("seeded-", await rejected.Content.ReadAsStringAsync(Ct));
            Assert.Equal(1, oauth.Exchanges);
        }
        Assert.Contains(outcome, receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
    }

    [Fact]
    public void BackendOAuthBearerAcceptsOpaqueValuesWithinOneSafeField()
    {
        foreach (var token in new[] { "a:b:c", "x.y.z", "a.b.c.d.e", "abc+/==", "v2:key=value", new string('x', 8185) })
            Assert.True(BackendAccess.ValidBearer(token));
        foreach (var token in new[] { "", "=", "===", " token", "two words", "a ", "a,b", "a\"b", "a\\b",
            "a\0b", "a\r\nb", "a\tb", "a\u007fb", "aéb", new string('x', 8186) })
            Assert.False(BackendAccess.ValidBearer(token));
    }
}

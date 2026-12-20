using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

/// <summary>Exercise the real bearer handler and stateless endpoint, replacing only the metadata transport.</summary>
[Collection(typeof(ConsoleCapture))]
public sealed partial class EntraTests : IAsyncLifetime
{
    [CollectionDefinition(DisableParallelization = true)]
    public sealed class ConsoleCapture;

    private const string Tenant = "11111111-1111-4111-8111-111111111111";
    private const string Other = "33333333-3333-4333-8333-333333333333";
    private const string Api = "55555555-5555-4555-8555-555555555555";
    private const string Client = "44444444-4444-4444-8444-444444444444";
    private const string Issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";
    private const string OtherIssuer = $"https://login.microsoftonline.com/{Other}/v2.0";
    private const string Template = "https://login.microsoftonline.com/{tenantid}/v2.0";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private readonly ExampleGraph graph = new();
    private readonly Provider provider = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly WebApplication app;

    public EntraTests()
    {
        graph.Edit("defaults", f => f["trustedProxies"] = new JsonArray("127.0.0.1"));
        graph.Edit("policies/engineering", p => p["anyOf"]![0]!["requiredScopes"] = new JsonArray("tools.read", "list"));
        graph.Edit("policies/engineering", p => p["anyOf"]![1]!["clientIds"]!.AsArray().Add("00444444-4444-4444-8444-444444444444"));
        graph.Edit("portals/east", p => p["apiAudiences"]!.AsArray().Add("77777777-7777-4777-8777-777777777777"));
        // The authentication fixture expects an empty catalog. Never dial the example endpoint.
        graph.Edit("portals/east", p => p["backends"] = new JsonArray());
        app = Create();
    }

    private WebApplication Create(params string[] args)
    {
        var app = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments, .. args]);
        var monitor = app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
        foreach (var portal in new[] { "east", "west" })
        {
            var options = monitor.Get($"DirectEntra:{portal}");
            options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                options.MetadataAddress!, new OpenIdConnectConfigurationRetriever(), provider);
        }
        return app;
    }

    public async ValueTask InitializeAsync()
    {
        await app.StartAsync(Cancellation);
        http.BaseAddress = new Uri(Assert.Single(app.Urls));
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await app.DisposeAsync();
        provider.Dispose();
        graph.Dispose();
    }

    private JwtBearerOptions East => app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("DirectEntra:east");

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task DeniesTheSameTokenAtItsExactExpiry()
    {
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300;
        var token = Token(p => p["exp"] = expiry);
        East.TimeProvider = new Clock(DateTimeOffset.FromUnixTimeSeconds(expiry - 1));
        await List(HttpStatusCode.OK, token);
        East.TimeProvider = new Clock(DateTimeOffset.FromUnixTimeSeconds(expiry));
        await List(HttpStatusCode.Unauthorized, token);
    }

    [Fact]
    public async Task MetadataTransportRejectsOtherDestinations()
    {
        foreach (var address in new[] { "https://untrusted.invalid/keys", "https://login.microsoftonline.com/other" })
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => East.Backchannel!.GetAsync(address, Cancellation));
            Assert.Equal("Untrusted Entra metadata endpoint.", failure.Message);
        }
    }

    private sealed class Provider : IDocumentRetriever, IDisposable
    {
        private RSA key = RSA.Create(2048);
        internal SecurityKey SigningKey => new RsaSecurityKey(key) { KeyId = keyId };
        private string keyId = "initial";
        internal int Reads;
        internal string? KeyIssuer = Template;
        internal string DiscoveryIssuer = Template;

        internal void Rotate()
        {
            key.Dispose();
            key = RSA.Create(2048);
            keyId = "rotated";
        }

        public Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            const string authority = "https://login.microsoftonline.com/organizations";
            const string keys = authority + "/discovery/v2.0/keys";
            if (address == authority + "/v2.0/.well-known/openid-configuration")
                return Task.FromResult(JsonSerializer.Serialize(new { issuer = DiscoveryIssuer, jwks_uri = keys }));
            Assert.Equal(keys, address);
            Interlocked.Increment(ref Reads);
            var parameters = key.ExportParameters(false);
            var jwk = new
            {
                use = "sig",
                kty = "RSA",
                alg = "RS256",
                issuer = KeyIssuer,
                kid = keyId,
                n = Base64UrlEncoder.Encode(parameters.Modulus),
                e = Base64UrlEncoder.Encode(parameters.Exponent)
            };
            return Task.FromResult(JsonSerializer.Serialize(new { keys = new[] { jwk } },
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        }

        public void Dispose() => key.Dispose();
    }

    private string Token(Action<JsonObject>? change = null, bool application = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = new JsonObject
        {
            ["iss"] = Issuer,
            ["tid"] = Tenant,
            ["ver"] = "2.0",
            ["aud"] = Api,
            ["azp"] = Client,
            ["oid"] = Guid.NewGuid().ToString(),
            ["name"] = "seeded-claim",
            ["nbf"] = now - 60,
            ["exp"] = now + 600,
            ["sub"] = "subject"
        };
        if (application)
        {
            payload["idtyp"] = "app";
            payload["roles"] = new JsonArray("Mcp.Invoke");
        }
        else
        {
            payload["scp"] = "tools.read list";
            payload["roles"] = new JsonArray("Operator");
            payload["groups"] = new JsonArray("22222222-2222-4222-8222-222222222222");
        }
        change?.Invoke(payload);
        return new JsonWebTokenHandler().CreateToken(payload.ToJsonString(),
            new SigningCredentials(provider.SigningKey, SecurityAlgorithms.RsaSha256));
    }

    private async Task<string?> List(HttpStatusCode expected, string? token = null, string host = "alias.example.org",
        Action<HttpRequestMessage>? change = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("MCP-Method", "tools/list");
        request.Headers.Add("Cookie", "session=seeded-cookie");
        if (token is not null)
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        request.Content = new StringContent("""
            {"jsonrpc":"2.0","id":13,"method":"tools/list","params":{"_meta":{
                "io.modelcontextprotocol/protocolVersion":"2026-07-28",
                "io.modelcontextprotocol/clientCapabilities":{}}}}
            """, Encoding.UTF8, "application/json");
        change?.Invoke(request);
        using var response = await http.SendAsync(request, Cancellation);
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        var output = response.Headers + body;
        Assert.DoesNotContain("seeded-", output);
        if (!string.IsNullOrEmpty(token))
            Assert.DoesNotContain(token, output);
        Assert.Equal(expected, response.StatusCode);
        Assert.Null(response.Headers.Location);
        if (expected == HttpStatusCode.OK)
        {
            var json = body.StartsWith('{') ? body :
                body.Split('\n').Single(line => line.StartsWith("data:"))[5..];
            var result = JsonNode.Parse(json)!;
            Assert.Equal(13, (int)result["id"]!);
            Assert.Empty(result["result"]!["tools"]!.AsArray());
            Assert.False(response.Headers.Contains("Mcp-Session-Id"));
        }
        else
            Assert.Empty(body);
        return response.Headers.WwwAuthenticate.SingleOrDefault()?.ToString();
    }

    [Fact]
    public async Task VerifiedUsersAndWorkloadsCanListWithoutAnInteractiveSession()
    {
        await List(HttpStatusCode.OK, Token());
        await List(HttpStatusCode.OK, Token(p => p["idtyp"] = "user"));
        await List(HttpStatusCode.OK, Token(p => p["aud"] = "77777777-7777-4777-8777-777777777777"));
        await List(HttpStatusCode.OK, Token(application: true));
    }

    [Fact]
    public async Task BearerAllowsMultipleSpacesOnlyInTheSeparator()
    {
        var token = Token();
        await List(HttpStatusCode.OK, " " + token);
        await List(HttpStatusCode.Unauthorized, "");
        await List(HttpStatusCode.Unauthorized, "\t" + token);
        await List(HttpStatusCode.Unauthorized, token.Insert(10, " "));
    }

    [Fact]
    public async Task CanonicalChallengeEvenForBrowserCookiesAndConflictingCredentials()
    {
        const string challenge = "Bearer resource_metadata=\"https://east.example.org/.well-known/oauth-protected-resource/mcp\", scope=\"mcp.access\"";
        Assert.Equal(challenge, await List(HttpStatusCode.Unauthorized));
        Assert.Equal(challenge + ", error=\"invalid_token\"", await List(HttpStatusCode.Unauthorized, "seeded-malformed"));
        await List(HttpStatusCode.Unauthorized, Token(),
            change: request => request.Headers.TryAddWithoutValidation("Authorization", "Bearer seeded-other"));
        await List(HttpStatusCode.Unauthorized, Token(),
            change: request => request.RequestUri = new Uri("/mcp?access_token=seeded-other", UriKind.Relative));
        await List(HttpStatusCode.NotFound, Token(), "unknown.example.org");
        Assert.Equal(0, provider.Reads);
    }

    [Fact]
    public async Task RejectsWrongSignatureAndUntrustedAudienceBeforeAuthorization()
    {
        var token = Token();
        var index = token.LastIndexOf('.') + 1;
        await List(HttpStatusCode.Unauthorized, token[..index] + (token[index] == 'A' ? 'B' : 'A') + token[(index + 1)..]);
        await List(HttpStatusCode.Unauthorized, token, "west.example.org");
        await List(HttpStatusCode.Unauthorized, Token(p => p["aud"] = Client));
        await List(HttpStatusCode.Unauthorized, Token(p => p["aud"] = new JsonArray(Api, Client)));
        await List(HttpStatusCode.Unauthorized, Token(p => p["aud"] = "https://east.example.org/mcp"));
    }

    [Fact]
    public async Task TenantIssuerAndKeyMustAgree()
    {
        await List(HttpStatusCode.Unauthorized, Token(p => p["tid"] = Other));
        await List(HttpStatusCode.Unauthorized, Token(p => p["iss"] = "https://untrusted.invalid/" + Tenant + "/v2.0"));
        await List(HttpStatusCode.Unauthorized, Token(p =>
        {
            var unknown = Guid.NewGuid().ToString();
            p["tid"] = unknown;
            p["iss"] = Issuer.Replace(Tenant, unknown);
        }));
        await List(HttpStatusCode.Forbidden, Token(OtherTenant));
        await List(HttpStatusCode.OK, Token(OtherTenant, application: true));

        static void OtherTenant(JsonObject p)
        {
            p["tid"] = Other;
            p["iss"] = OtherIssuer;
        }
    }

    [Theory]
    [InlineData(Template, Template, HttpStatusCode.OK)]
    [InlineData(Template, Issuer, HttpStatusCode.OK)]
    [InlineData(Issuer, Issuer, HttpStatusCode.OK)]
    [InlineData(Template, OtherIssuer, HttpStatusCode.Unauthorized)]
    [InlineData(OtherIssuer, OtherIssuer, HttpStatusCode.Unauthorized)]
    [InlineData(OtherIssuer, Template, HttpStatusCode.Unauthorized)]
    [InlineData(Template, null, HttpStatusCode.Unauthorized)]
    [InlineData(Template, " ", HttpStatusCode.Unauthorized)]
    public async Task DiscoveryAndSigningKeyMustBothCoverTheTokenIssuer(
        string discovery, string? key, HttpStatusCode expected)
    {
        provider.DiscoveryIssuer = discovery;
        provider.KeyIssuer = key;
        await List(expected, Token());
    }

    [Fact]
    public async Task NewSigningKeyBecomesUsableAfterAutomaticRefresh()
    {
        await List(HttpStatusCode.OK, Token());
        provider.Rotate();
        var token = Token();
        await List(HttpStatusCode.Unauthorized, token);
        // IdentityModel can refresh asynchronously after a key miss.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var manager = East.ConfigurationManager!;
        while (!(await manager.GetConfigurationAsync(timeout.Token)).SigningKeys.Any(key => key.KeyId == "rotated"))
            await Task.Delay(10, timeout.Token);
        await List(HttpStatusCode.OK, token);
        Assert.True(provider.Reads >= 2);
    }

    [Fact]
    public async Task LifetimeClaimsMustBeJsonNumbers()
    {
        await List(HttpStatusCode.Unauthorized, Token(p => p["exp"] = p["exp"]!.ToString()));
        await List(HttpStatusCode.Unauthorized, Token(p => p["nbf"] = p["nbf"]!.ToString()));
        await List(HttpStatusCode.OK, Token(p => p.Remove("nbf")));
    }

    [Fact]
    public async Task RejectsExpiredFutureAndIncompleteTokens()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await List(HttpStatusCode.Unauthorized, Token(p => p["exp"] = now - 1));
        await List(HttpStatusCode.Unauthorized, Token(p => p["nbf"] = now + 60));
        foreach (var claim in new[] { "exp", "iss", "tid", "ver", "oid", "azp", "aud", "scp" })
            await List(HttpStatusCode.Unauthorized, Token(p => p.Remove(claim)));
        await List(HttpStatusCode.Unauthorized, Token(p => p["oid"] = Guid.Empty.ToString()));
        await List(HttpStatusCode.Unauthorized, Token(p => p["ver"] = "1.0"));
    }

    [Fact]
    public async Task SignedIdentifiersMustBeNonemptyHyphenatedGuids()
    {
        await List(HttpStatusCode.OK, Token(p => p["azp"] = "00444444-4444-4444-8444-444444444444", application: true));
        await List(HttpStatusCode.Unauthorized, Token(p => p["azp"] = "0x444444-4444-4444-8444-444444444444", application: true));
        await List(HttpStatusCode.Unauthorized, Token(p => p["oid"] = "+1234567-1234-4234-8234-123456789012"));
        await List(HttpStatusCode.Unauthorized, Token(p => p["groups"] = new JsonArray(" 22222222-2222-4222-8222-222222222222 ")));
        await List(HttpStatusCode.Unauthorized, Token(p => p["groups"]!.AsArray().Add(Guid.Empty.ToString())));
        await List(HttpStatusCode.OK, Token(p => p["oid"] = "ABCDEF01-1234-4234-8234-1234567890ab"));
    }

    [Fact]
    public async Task IdTokensAndAmbiguousActorTypesCannotBeUsedAsAccessTokens()
    {
        await List(HttpStatusCode.Unauthorized, Token(p =>
        {
            p.Remove("scp");
            p["nonce"] = "seeded-nonce";
        }));
        await List(HttpStatusCode.Unauthorized, Token(p => p["idtyp"] = "app"));
        await List(HttpStatusCode.Unauthorized, Token(p => p["idtyp"] = "other"));
        await List(HttpStatusCode.Unauthorized, Token(p => p["scp"] = new JsonArray("tools.read list")));
        await List(HttpStatusCode.Unauthorized, Token(p => p.Remove("idtyp"), application: true));
        await List(HttpStatusCode.Unauthorized, Token(p => p.Remove("oid"), application: true));
    }

    [Fact]
    public async Task ApplicationPermissionsAndCallingClientAreMandatory()
    {
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p.Remove("roles"), application: true)));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p["roles"] = new JsonArray("mcp.invoke"), application: true)));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p["azp"] = Api, application: true)));
        await List(HttpStatusCode.OK, Token(application: true));
    }

    [Fact]
    public async Task GroupOverageOrMissingGroupFailsOnlyGroupDependentAccess()
    {
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p.Remove("groups"))));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p["groups"] = new JsonArray(Tenant))));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p["hasgroups"] = true)));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(Overage)));
        await List(HttpStatusCode.OK, Token(Overage, application: true));

        static void Overage(JsonObject p)
        {
            p["_claim_names"] = new JsonObject { ["groups"] = "src1" };
            p["_claim_sources"] = new JsonObject
            {
                ["src1"] = new JsonObject { ["endpoint"] = "https://untrusted.invalid/seeded-url" }
            };
        }
    }

    [Fact]
    public async Task ScopeChallengeOnlyWhenRemainingConditionsAreSatisfied()
    {
        Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"tools.read list\"",
            await List(HttpStatusCode.Forbidden, Token(p => p["scp"] = "tools.read List")));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p =>
        {
            p["scp"] = "read";
            p.Remove("groups");
        })));
        Assert.Null(await List(HttpStatusCode.Forbidden, Token(p => p["roles"] = new JsonArray("operator"))));
    }
}

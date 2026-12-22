using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using System.Text.RegularExpressions;
using MCPGateway.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const string BackendIssuer = "https://login.example.org/tenant";
    private const string BackendRedirect = Origin + "signin-backend";
    private const string BackendResource = "https://search.example.org/v2/mcp";
    private const string BackendForm = "/connections/backend";
    private const string BackendAuthorize = "https://login.example.org/authorize";

    private sealed class IndependentProvider : HttpMessageHandler
    {
        internal const string CloudflareIssuer = "https://mcp.cloudflare.com";
        internal bool Deny { get; set; }
        internal bool Cloudflare { get; init; }
        internal bool Offline { get; init; }
        internal string Access { get; set; } = "seeded-independent-access";
        internal bool Alternate { get; set; }
        internal string ExpectedSecret { get; set; } = "seeded-secret";
        internal const string AlternateResource = "https://tickets.example.org/v2/mcp";
        internal string Endpoint => Alternate ? AlternateResource : Cloudflare ? CloudflareIssuer + "/mcp" : BackendResource;
        internal string ConsentScopes => Alternate ? "tickets.read" : Cloudflare ? "user:read account:read" + (Offline ? " offline_access" : "") : "issues.read";
        internal string IssuerPath { get; set; } = "";
        private string Authority => Cloudflare ? CloudflareIssuer + IssuerPath : BackendIssuer;
        private string Authorization => Cloudflare ? CloudflareIssuer + "/authorize" : BackendAuthorize;
        private string Token => Cloudflare ? CloudflareIssuer + "/token" : "https://login.example.org/token";
        private string Registration => Cloudflare ? CloudflareIssuer + "/register" : "https://login.example.org/register";
        internal string CallbackUri => ExpectedCallback + (AdvertisesIssuer ? "" : "/dbb4306f4818a1ae8bf8f90f2fc99f368ee6c7bd432703c2bdc51c1465cf6328");
        internal string ExpectedCallback { get; set; } = BackendRedirect;
        internal string? Revocation { get; set; }
        internal Func<CancellationToken, Task<HttpResponseMessage>>? Revoke { get; set; }
        internal List<string> Revoked { get; } = [];

        internal string Method { get; init; } = "none";
        internal bool AdvertisesIssuer => !Metadata && !OmitIssuerSupport;
        internal bool OmitIssuerSupport { get; set; }
        internal bool Metadata { get; init; }
        internal string Registered { get; set; } = "controlled-client";
        private string ClientId => Metadata ? Document : Registered;
        internal int Lifetime { get; set; } = 3600;
        internal bool IssueRefresh { get; set; } = true;
        internal Func<CancellationToken, Task>? OnMetadata { get; set; }
        internal HttpMessageInvoker? TokenTransport { get; set; }
        internal Func<CancellationToken, Task<HttpResponseMessage>>? Refresh { get; set; }
        internal System.Collections.Concurrent.ConcurrentQueue<string> Submitted { get; } = new();
        internal Func<CancellationToken, Task>? OnRegistration { get; set; }
        internal int Registrations;
        internal int Exchanges;
        internal string? Challenge;
        internal string? Proof;
        internal string? Fault { get; set; }
        internal TaskCompletionSource? Stall { get; set; }
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Attach(WebApplication app)
        {
            var options = app.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("BackendOAuth");
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = this);
        }

        internal string Accept(Uri uri)
        {
            Assert.Equal(Authorization, uri.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal("code", query["response_type"].ToString());
            Assert.Equal(ClientId, query["client_id"].ToString());
            Assert.Equal(CallbackUri, query["redirect_uri"].ToString());
            Assert.Equal(Endpoint, query["resource"].ToString());
            Assert.Equal(ConsentScopes, query["scope"].ToString());
            Assert.Equal("S256", query["code_challenge_method"].ToString());
            Challenge = query["code_challenge"].ToString();
            Assert.Equal(43, Challenge.Length);
            Assert.Equal(8, query.Count);
            var state = query["state"].ToString();
            Assert.Equal(43, state.Length);
            return CallbackUri + (Deny ? "?error=denied" : "?code=seeded-independent-code") + "&state=" + state + "&iss=" + Uri.EscapeDataString(Authority);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            if (Method == "client_secret_basic" && request.RequestUri!.AbsolutePath == "/token")
            {
                Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                Assert.Equal("controlled-client:seeded-secret", System.Text.Encoding.ASCII.GetString(
                    Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            }
            else
                Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("X-Backend-Token"));
            switch (request.RequestUri!.AbsoluteUri)
            {
                case CloudflareIssuer + "/.well-known/oauth-protected-resource/mcp" when Cloudflare:
                case "https://search.example.org/.well-known/oauth-protected-resource/v2/mcp" when !Cloudflare && !Alternate:
                case "https://tickets.example.org/.well-known/oauth-protected-resource/v2/mcp" when Alternate:
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return Reply(new
                    {
                        resource = Fault == "resource" ? Resource : Endpoint,
                        authorization_servers = Fault == "multiple" ? new[] { Authority, Authority + "/another" } : [Authority],
                        scopes_supported = Cloudflare ? new[] { "user:read", "account:read" } : [ConsentScopes]
                    });
                case CloudflareIssuer + "/.well-known/oauth-authorization-server/tenant" when Cloudflare && IssuerPath == "/tenant":
                case CloudflareIssuer + "/.well-known/oauth-authorization-server" when Cloudflare && IssuerPath == "":
                case "https://login.example.org/.well-known/oauth-authorization-server/tenant" when !Cloudflare:
                    Assert.Equal(HttpMethod.Get, request.Method);
                    if (OnMetadata != null)
                        await OnMetadata(ct);
                    var server = JsonSerializer.SerializeToNode(new
                    {
                        issuer = Fault == "issuer" ? Issuer : Authority,
                        authorization_endpoint = Authorization,
                        authorization_response_iss_parameter_supported = AdvertisesIssuer,
                        client_id_metadata_document_supported = Metadata,
                        token_endpoint = Fault == "token" ? Origin + "token" : Token,
                        registration_endpoint = Registration,
                        token_endpoint_auth_methods_supported = new[] { Method },
                        response_types_supported = new[] { "code" },
                        code_challenge_methods_supported = new[] { Fault == "pkce" ? "plain" : "S256" }
                    })!;
                    if (OmitIssuerSupport)
                        server.AsObject().Remove("authorization_response_iss_parameter_supported");
                    if (Revocation != null)
                        server["revocation_endpoint"] = Revocation;
                    if (Cloudflare)
                    {
                        server["protected_resources"] = new JsonArray(Fault == "audience" ? Resource : Endpoint);
                        var advertised = new JsonArray("user:read", "account:read");
                        if (Fault != "missing-offline")
                            advertised.Add("offline_access");
                        if (Fault != "missing-list")
                            server["scopes_supported"] = advertised;
                    }
                    return Reply(server);
                case var path when path == Registration:
                    Interlocked.Increment(ref Registrations);
                    Assert.Equal(HttpMethod.Post, request.Method);
                    var registration = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                    Assert.Equal("MCPGateway", (string?)registration["client_name"]);
                    Assert.Equal("none", (string?)registration["token_endpoint_auth_method"]);
                    Assert.Equal(CallbackUri, (string?)Assert.Single(registration["redirect_uris"]!.AsArray()));
                    if (OnRegistration != null)
                        await OnRegistration(ct);
                    var registered = new JsonObject
                    {
                        ["client_id"] = Registered,
                        ["client_secret"] = "seeded-unsolicited-secret",
                        ["redirect_uris"] = new JsonArray(Fault == "redirect" ? Redirect : CallbackUri)
                    };
                    if (Fault != "missing-method")
                        registered["token_endpoint_auth_method"] = Fault == "changed-method" ? "client_secret_post" : "none";
                    return Reply(registered);
                case "https://login.example.org/revoke":
                    Assert.Equal(HttpMethod.Post, request.Method);
                    var revoke = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                    Assert.Equal(ClientId, revoke["client_id"].ToString());
                    Assert.Equal(IssueRefresh ? "refresh_token" : "access_token", revoke["token_type_hint"].ToString());
                    Assert.Equal(3, revoke.Count);
                    Revoked.Add(revoke["token"].ToString());
                    return await Revoke!(ct);
                default:
                    Assert.Equal(Token, request.RequestUri.AbsoluteUri);
                    Assert.Equal(HttpMethod.Post, request.Method);
                    if (TokenTransport != null)
                        return await TokenTransport.SendAsync(request, ct);
                    var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                    if (Method != "client_secret_basic")
                        Assert.Equal(ClientId, form["client_id"].ToString());
                    if (Method == "client_secret_post")
                        Assert.Equal(ExpectedSecret, form["client_secret"].ToString());
                    Assert.Equal(Endpoint, form["resource"].ToString());
                    if (form["grant_type"] == "refresh_token")
                    {
                        Submitted.Enqueue(form["refresh_token"].ToString());
                        Assert.Equal(Method switch { "client_secret_basic" => 3, "client_secret_post" => 5, _ => 4 }, form.Count);
                        Assert.NotNull(Refresh);
                        return await Refresh(ct);
                    }
                    Exchanges++;
                    Assert.Equal("authorization_code", form["grant_type"].ToString());
                    Assert.Equal("seeded-independent-code", form["code"].ToString());
                    Assert.Equal(CallbackUri, form["redirect_uri"].ToString());
                    Proof = form["code_verifier"].ToString();
                    Assert.Equal(Challenge, Pkce(Proof));
                    Assert.Equal(Method switch { "client_secret_basic" => 5, "client_secret_post" => 7, _ => 6 }, form.Count);
                    Entered.TrySetResult();
                    if (Stall != null)
                        await Stall.Task.WaitAsync(ct);
                    if (Fault == "down")
                        return Rejection(HttpStatusCode.ServiceUnavailable, "seeded-provider-error");
                    var tokens = JsonSerializer.SerializeToNode(new
                    {
                        access_token = Access,
                        token_type = "Bearer",
                        expires_in = Fault == "expiry" ? 0 : Lifetime,
                        iss = Fault == "grant-issuer" ? Issuer : Authority,
                        resource = Fault == "grant-resource" ? Resource : Endpoint,
                        scope = Fault switch
                        {
                            "scope" => "issues.write",
                            "extra-offline" => ConsentScopes + " offline_access",
                            _ => ConsentScopes
                        },
                        sub = "different-backend-user",
                        email = "seeded-person@example.test"
                    })!;
                    if (IssueRefresh)
                        tokens["refresh_token"] = "seeded-independent-refresh";
                    return Reply(tokens);
            }
        }
    }

    private void BackendGraph()
    {
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = ExampleGraph.Mappings("search"));
        graph.Edit("backends/search", b =>
        {
            b["endpoint"] = BackendResource;
            b["auth"] = new JsonObject
            {
                ["mode"] = "oauth",
                ["registration"] = "dynamic",
                ["issuer"] = BackendIssuer,
                ["scopes"] = new JsonArray("issues.read")
            };
        });
    }

    private IBackendGrant SearchGrant(WebApplication app, string? client = Client) =>
        app.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "search", SearchCaller(client));

    private CallerContext SearchCaller(string? client = Client) => grantCaller with
    {
        Identity = new("login.microsoftonline.com", false, Guid.Parse(Tenant), Guid.Parse(provider.UserId)),
        OAuthClientId = client
    };

    private static string Field(string html, string key = "csrf") =>
        Regex.Match(html, $"name=\"{key}\" value=\"([^\"]+)\"").Groups[1].Value;

    private async Task<(string Cookies, string Csrf)> Consent(HttpClient a, HttpClient b, string? client = Client,
        IndependentProvider? backend = null, Action<string>? review = null)
    {
        var start = await Begin(a, provider, client);
        using var page = await Send(b, start.Path, start.Cookies);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("seeded-", html);
        var cookies = Cookies(page);
        if (client == null)
        {
            using var selected = await Send(a, "/connections", cookies, new()
            {
                ["csrf"] = Field(html),
                ["client"] = Field(html, "client")
            });
            Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
            html = await selected.Content.ReadAsStringAsync(Ct);
            cookies += "; " + Cookies(selected);
        }
        review?.Invoke(html);
        Assert.Contains(client ?? Proxy, html);
        Assert.Contains(backend?.Endpoint ?? BackendResource, html);
        Assert.Contains(backend?.ConsentScopes ?? "issues.read", html);
        return (cookies, Field(html));
    }

    private static Task<HttpResponseMessage> Choose(HttpClient http, (string Cookies, string Csrf) page, string action) =>
        Send(http, BackendForm, page.Cookies, new() { ["action"] = action, ["csrf"] = page.Csrf });

    private async Task<(string Path, string Cookies)> Connect(HttpClient a, HttpClient b, IndependentProvider oauth, string client = Client)
    {
        var page = await Consent(a, b, client, oauth);
        using var redirect = await Choose(a, page, "connect");
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal("no-referrer", Assert.Single(redirect.Headers.GetValues("Referrer-Policy")));
        var callback = new Uri(oauth.Accept(redirect.Headers.Location!));
        return (callback.PathAndQuery, Cookies(redirect) + "; " + page.Cookies);
    }

    private static async Task<string> CompleteLogin(HttpClient http, HttpResponseMessage result, string cookies, string client = Client,
        Action<string>? session = null)
    {
        var html = await result.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.DoesNotContain("seeded-", html);
        using var finish = await Send(http, "/finish", cookies + "; " + Cookies(result),
            new() { ["action"] = "finish", ["csrf"] = Field(html) });
        Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
        session?.Invoke(Cookies(finish));
        return await Redeem(http, QueryHelpers.ParseQuery(finish.Headers.Location!.Query)["code"].ToString(), client);
    }

    private static async Task<HttpResponseMessage> Receipt(HttpClient http, HttpResponseMessage callback, string cookies)
    {
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.True(callback.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", Assert.Single(callback.Headers.GetValues("Referrer-Policy")));
        Assert.Empty(await callback.Content.ReadAsByteArrayAsync(Ct));
        var location = callback.Headers.Location!.OriginalString;
        Assert.StartsWith("/connections/complete/", location);
        Assert.DoesNotContain("?", location);
        return await Send(http, location, cookies + "; " + Cookies(callback));
    }

    [Fact]
    public async Task BackendOAuthConsentCrossesReplicasIsolatesClientsAndProtectsCredentials()
    {
        BackendGraph();
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        using var oauth = new IndependentProvider();
        await using var target = new WireBackend();
        await target.StartAsync();
        string reference;
        await using (var left = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        await using (var right = await StartAsync(graph, provider, endpoint: receiver.Endpoint))
        {
            foreach (var app in new[] { left, right })
            {
                oauth.Attach(app);
                target.Attach(app);
            }
            using var a = Http(left);
            using var b = Http(right);
            var consent = await Consent(a, b);
            using var missing = await Choose(a, ("", consent.Csrf), "connect");
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            using var forged = await Choose(a, (consent.Cookies, new string('x', 43)), "connect");
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            using var cancelled = await Choose(a, consent, "cancel");
            Assert.Null(cancelled.Headers.Location);
            using var after = await Choose(b, consent, "connect");
            Assert.Equal(HttpStatusCode.BadRequest, after.StatusCode);
            Assert.Equal(0, oauth.Registrations);

            var request = await Connect(a, b, oauth);
            using var detached = await Send(b, request.Path, "");
            Assert.Equal(HttpStatusCode.BadRequest, detached.StatusCode);
            using var refused = await Send(b, request.Path.Replace("code=seeded-independent-code",
                "error=access_denied&error_description=seeded-untrusted"), request.Cookies);
            using var denial = await Receipt(a, refused, request.Cookies);
            Assert.Contains("declined", await denial.Content.ReadAsStringAsync(Ct));
            using var stale = await Send(a, request.Path, request.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            Assert.Null(await SearchGrant(left).ReadAsync(Ct));
            Assert.Equal(0, oauth.Exchanges);

            var callback = await Connect(b, a, oauth);
            using var accepted = await Send(a, callback.Path, callback.Cookies);
            using var result = await Receipt(b, accepted, callback.Cookies);
            reference = await CompleteLogin(a, result, callback.Cookies);
            using var replayed = await Send(b, callback.Path, callback.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
            Assert.Equal(1, oauth.Exchanges);
            Assert.Equal(1, oauth.Registrations);
            Assert.Single((await WireBackend.SendAsync(b, reference))["result"]!["tools"]!.AsArray());
            Assert.NotNull((await Call(a, reference))["result"]);
            Assert.All(target.Messages, m =>
            {
                Assert.Equal("Bearer seeded-independent-access", m.Headers["Authorization"]);
                Assert.False(m.Headers.ContainsKey("Cookie"));
                Assert.False(m.Headers.ContainsKey("X-Backend-Token"));
            });

            var other = await Consent(a, b, Document);
            using var skipped = await Choose(a, other, "skip");
            var otherToken = await CompleteLogin(b, skipped, other.Cookies, Document);
            Assert.Empty((await WireBackend.SendAsync(a, otherToken))["result"]!["tools"]!.AsArray());
            Assert.NotNull((await Call(b, otherToken))["error"]);
            var direct = provider.AccessToken!;
            Assert.Empty((await WireBackend.SendAsync(a, direct))["result"]!["tools"]!.AsArray());
            using var approval = await Choose(b, await Consent(a, b, null), "approve");
            Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
            Assert.NotNull((await Call(a, direct))["result"]);
            Assert.NotNull((await Call(b, otherToken))["error"]);
            Assert.Equal(2, target.Calls.Count());
        }
        foreach (var value in new[] { "seeded-", oauth.Challenge!, oauth.Proof!, provider.AccessToken!, provider.UserId, reference })
            Assert.DoesNotContain(value, receiver.Raw);
        Assert.Contains("BackendOAuth", receiver.Raw);
        Assert.Contains("Skip", receiver.Raw);
    }
    [Fact]
    public async Task BackendOAuthRejectsWrongEndpointsIssuerIdentityAndExpiredState()
    {
        BackendGraph();
        await using var app = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider();
        oauth.Attach(app);
        using var http = Http(app);
        foreach (var fault in new[] { "issuer", "token", "resource", "pkce" })
        {
            oauth.Fault = fault;
            using var invalid = await Choose(http, await Consent(http, http), "connect");
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Null(invalid.Headers.Location);
        }
        Assert.Equal(0, oauth.Registrations);
        oauth.Fault = null;
        foreach (var fault in new[] { "issuer", "missing", "denial", "tenant", "user", "expired", "scope", "expiry" })
        {
            var callback = await Connect(http, http, oauth);
            var cookies = callback.Cookies;
            var path = callback.Path;
            switch (fault)
            {
                case "issuer":
                    path = path.Split("&iss")[0] + "&iss=foreign";
                    break;
                case "missing":
                    path = path.Split("&iss")[0];
                    break;
                case "denial":
                    path = path.Split("&iss")[0].Replace("code=seeded-independent-code", "error=denied");
                    break;
                case "tenant":
                case "user":
                    // Simulate another verified portal sign-in in this same browser.
                    var identity = new CallerContext.Principal("login.microsoftonline.com", false,
                        fault == "tenant" ? Guid.NewGuid() : Guid.Parse(Tenant),
                        fault == "user" ? Guid.NewGuid() : Guid.Parse(provider.UserId));
                    var switched = app.Services.GetRequiredService<IDataProtectionProvider>()
                        .CreateProtector("portal-user-v1", "cloudflare-mcp").Protect(JsonSerializer.Serialize(identity));
                    cookies = Regex.Replace(cookies, "__Host-portal-user=[^;]+", "__Host-portal-user=" + switched);
                    break;
                case "expired":
                    await Sql("""UPDATE backend_auth.logins SET "ExpiresAt" = clock_timestamp()""");
                    break;
                default:
                    oauth.Fault = fault;
                    break;
            }
            using var rejected = await Send(http, path, cookies);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Null(rejected.Headers.Location);
            Assert.DoesNotContain("seeded-", await rejected.Content.ReadAsStringAsync(Ct));
            Assert.Null(await SearchGrant(app).ReadAsync(Ct));
            using var replayed = await Send(http, callback.Path, callback.Cookies);
            Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
            oauth.Fault = null;
        }
        Assert.Equal(2, oauth.Exchanges);
    }

    [Fact]
    public async Task BackendOAuthAtlassianExampleValidatesWithExistingMountsAndSingleReadOnlyTool()
    {
        graph.Edit("defaults", d => d["tools"]!["allow"] = new JsonArray("*"));
        File.Copy(Path.Combine(graph.Root, "atlassian/atlassian.json"), Path.Combine(graph.Root, "backends/atlassian.json"));
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = ExampleGraph.Mappings("atlassian"));
        Assert.Equal(0, await Program.Main(["--validate", .. graph.Arguments]));
        var backend = Assert.Single(graph.Load().Portals[Host].Backends);
        Assert.Equal("https://mcp.atlassian.com/v2/mcp", backend.Endpoint.AbsoluteUri);
        Assert.False(backend.Options.AllowAll);
        Assert.Equal("getAccessibleAtlassianResources", Assert.Single(backend.Options.Allow));
    }

    [Theory]
    [InlineData("client_secret_post")]
    [InlineData("client_secret_basic")]
    [InlineData("none")]
    public async Task BackendOAuthUsesTheConfiguredRegistrationAndOnlyAuthenticatesToTheTokenEndpoint(string method)
    {
        BackendGraph();
        using var oauth = new IndependentProvider { Method = method, Metadata = method == "none" };
        File.WriteAllText(Path.Combine(graph.Secrets, "test_secret"), "seeded-secret");
        graph.Edit("backends/search", backend =>
        {
            var auth = backend["auth"]!;
            auth["registration"] = oauth.Metadata ? "clientMetadata" : "preRegistered";
            auth["clientId"] = oauth.Metadata ? Document : "controlled-client";
            if (!oauth.Metadata)
                auth["clientSecretFile"] = "test_secret";
        });
        var clock = new RefreshClock();
        oauth.Lifetime = 60;
        oauth.Refresh = _ => Task.FromResult(Refreshed());
        await using var app = await StartAsync(graph, provider, time: clock);
        await using var target = new WireBackend();
        await target.StartAsync();
        target.Attach(app);
        oauth.Attach(app);
        using var http = Http(app);
        var callback = await Connect(http, http, oauth);
        var path = oauth.Metadata ? callback.Path.Split("&iss")[0] : callback.Path;
        using var accepted = await Send(http, path, callback.Cookies);
        using var result = await Receipt(http, accepted, callback.Cookies);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(0, oauth.Registrations);
        Assert.Equal(1, oauth.Exchanges);
        Assert.True((await SearchGrant(app).ReadAsync(Ct))!.Approved);
        var token = await CompleteLogin(http, result, callback.Cookies);
        clock.Advance(61);
        Assert.NotNull((await Call(http, token))["result"]);
        Assert.Equal(FirstRefresh, Assert.Single(oauth.Submitted));
        Assert.Equal("Bearer " + NextBearer, Assert.Single(target.Calls).Headers["Authorization"]);
        Assert.Equal(0, oauth.Registrations);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("missing-method")]
    [InlineData("changed-method")]
    public async Task BackendOAuthRequiresTheExactRegisteredRedirectAndPublicMethod(string fault)
    {
        BackendGraph();
        await using var app = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider { Fault = fault };
        oauth.Attach(app);
        using var http = Http(app);
        using var result = await Choose(http, await Consent(http, http), "connect");
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Null(result.Headers.Location);
        Assert.Equal(0, oauth.Exchanges);
    }

    private static async Task Replace(IBackendGrant grant)
    {
        var state = await grant.BeginAsync("browser", "seeded-verifier", Ct);
        Assert.NotNull(state);
        var login = await grant.TakeAsync("browser", state, Ct);
        Assert.NotNull(login);
        Assert.True(await login.CommitAsync(new BackendTokens("seeded-same-token", DateTimeOffset.UtcNow.AddMinutes(10)),
            ["issues.read"], "independent-user", Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackendOAuthStalledExchangeCannotBlockOrUndoReplacementOrDisconnect(bool replace)
    {
        BackendGraph();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var oauth = new IndependentProvider { Stall = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        var grant = SearchGrant(left);
        await Replace(grant);
        var callback = await Connect(a, b, oauth);
        var exchange = Send(b, callback.Path, callback.Cookies);
        await oauth.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        using var competing = await Send(a, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, competing.StatusCode);
        if (replace)
            await Replace(grant).WaitAsync(TimeSpan.FromSeconds(3), Ct);
        else
            Assert.True(await grant.RemoveAsync((await grant.ReadAsync(Ct))!.Generation, Ct));
        oauth.Stall.SetResult();
        using var result = await exchange;
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(1, oauth.Exchanges);
        Assert.Equal(replace ? "seeded-same-token" : null, (await grant.ReadAsync(Ct))?.Access(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("withdrawn")]
    [InlineData("replacement")]
    [InlineData("login")]
    [InlineData("allowed")]
    public async Task BackendOAuthRechecksConsentAndDeadlinesAcrossRounds(string change)
    {
        var token = await Redeem(first, await Code());
        BackendGraph();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        await using var target = new WireBackend
        {
            Reply = (m, n) => m.Method != "tools/call" ? null : n switch
            {
                1 => Prompt(1, "seeded-state"),
                2 => """{"resultType":"input_required","requestState":"seeded-next"}""",
                _ => null
            }
        };
        await target.StartAsync();
        target.Attach(left);
        target.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        await Replace(SearchGrant(left));
        var pending = (await Call(a, token))["result"];
        Assert.NotNull(pending);
        Assert.Single(target.Calls);
        switch (change)
        {
            case "expiry":
                await Sql("""UPDATE backend_auth.named_grants SET "ExpiresAt" = clock_timestamp()""");
                break;
            case "withdrawn":
                await Replace(SearchGrant(right, Document));
                Assert.False((await SearchGrant(left).ReadAsync(Ct))!.Approved);
                break;
            case "replacement":
                await Replace(SearchGrant(right));
                break;
            case "login":
                right.Services.GetRequiredService<IOptionsMonitor<AuthenticationSchemeOptions>>()
                    .Get("ReferenceBearer").TimeProvider = new Clock(DateTimeOffset.UtcNow.AddHours(1));
                await WireBackend.SendAsync(b, token, "find__search", expected: HttpStatusCode.Unauthorized,
                    edit: p =>
                    {
                        p["requestState"] = pending["requestState"]!.DeepClone();
                        p["inputResponses"] = new JsonObject { ["x"] = new JsonObject() };
                    });
                Assert.Single(target.Calls);
                return;
        }
        var final = await Call(b, token, pending, 2);
        Assert.NotNull(final[change == "allowed" ? "result" : "error"]);
        Assert.Equal(change == "allowed" ? 3 : 1, target.Calls.Count());
    }
}

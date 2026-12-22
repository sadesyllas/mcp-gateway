using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests(OAuthDatabase database) : IClassFixture<OAuthDatabase>, IAsyncLifetime
{
    private readonly ExampleGraph graph = new();
    private readonly Provider provider = new();
    private WebApplication one = null!;
    private WebApplication two = null!;
    private HttpClient first = null!;
    private HttpClient second = null!;
    private NpgsqlConnection db = null!;

    public async ValueTask InitializeAsync()
    {
        var connection = await database.CreateAsync(Ct);
        db = new NpgsqlConnection(connection);
        await db.OpenAsync(Ct);
        Configure(graph, connection);
        one = await StartAsync(graph, provider);
        two = await StartAsync(graph, provider);
        first = Http(one);
        second = Http(two);
    }

    public async ValueTask DisposeAsync()
    {
        first.Dispose();
        second.Dispose();
        await one.DisposeAsync();
        await two.DisposeAsync();
        provider.Dispose();
        // Each test has a unique disposable database. Do not retain its idle
        // connections against the shared test server's connection limit.
        NpgsqlConnection.ClearPool(db);
        await db.DisposeAsync();
        graph.Dispose();
    }

    private async Task<object?> Sql(string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Host = "cloudflare-mcp.mcpgateway.test";
    private const string Origin = "https://" + Host + "/";
    private const string ApplicationIdUri = "api://" + Api;
    private const string Resource = Origin + "mcp";
    private const string Callback = Origin + "signin-entra/cloudflare-mcp";
    private const string Tenant = "11111111-1111-4111-8111-111111111111";
    private const string Proxy = "44444444-4444-4444-8444-444444444444";
    private const string Api = "55555555-5555-4555-8555-555555555555";
    private const string Authority = "https://login.microsoftonline.com/" + Tenant;
    private const string Issuer = Authority + "/v2.0";
    private const string Document = "https://client.example.org/oauth.json";
    private const string WebRedirect = "https://client.example.org/return";
    private const string Redirect = "http://127.0.0.1:38081/return";
    private const string Client = "cli";
    private const string State = "seeded-client-state";
    private const string Verifier = "seeded-verifier-ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private sealed class Provider : HttpMessageHandler
    {
        private readonly RSA key = RSA.Create(2048);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string,
            (string Challenge, string Nonce, string Proxy, string Audience, string Callback)> codes = new();

        internal string Issue(string challenge, string nonce, string proxy, string audience, string callback)
        {
            var code = "seeded-code-" + Guid.NewGuid().ToString("N");
            Assert.True(codes.TryAdd(code, (challenge, nonce, proxy, audience, callback)));
            return code;
        }

        internal string BrowserCallback = Callback;
        internal string? Nonce;
        internal string? Challenge;
        internal string? AccessToken;
        internal string? IdToken;
        internal string? DocumentOverride;
        internal int Exchanges;
        internal int MetadataReads;
        internal Func<CancellationToken, Task>? BeforeMetadata;
        internal string IdIssuer = Issuer;
        internal int Lifetime = 600;
        internal string Audience = Api;
        internal string Scope = "mcp.access";
        internal string UserId = "99999999-9999-4999-8999-999999999999";

        internal OpenIdConnectConfiguration Configuration()
        {
            var parameters = key.ExportParameters(false);
            var jwk = new JsonWebKey
            {
                Kty = "RSA",
                Kid = "test",
                N = Base64UrlEncoder.Encode(parameters.Modulus),
                E = Base64UrlEncoder.Encode(parameters.Exponent)
            };
            jwk.AdditionalData.Add("issuer", Issuer);
            return new()
            {
                Issuer = Issuer,
                AuthorizationEndpoint = Authority + "/oauth2/v2.0/authorize",
                TokenEndpoint = Authority + "/oauth2/v2.0/token",
                JsonWebKeySet = new JsonWebKeySet { Keys = { jwk } },
                SigningKeys = { jwk }
            };
        }

        private SigningCredentials Credentials() =>
            new(new RsaSecurityKey(key) { KeyId = "test" }, SecurityAlgorithms.RsaSha256);

        private JsonObject Claims()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new JsonObject
            {
                ["iss"] = Issuer,
                ["aud"] = Audience,
                ["sub"] = "subject",
                ["tid"] = Tenant,
                ["oid"] = UserId,
                ["iat"] = now,
                ["nbf"] = now - 60,
                ["exp"] = now + 600,
                ["ver"] = "2.0"
            };
        }

        internal string DirectToken(string application, string role = "Operator")
        {
            var claims = Claims();
            claims["azp"] = application;
            claims["scp"] = Scope;
            claims["roles"] = new JsonArray("Operator", role == "Operator" ? "Engineer" : role);
            claims["groups"] = new JsonArray("22222222-2222-4222-8222-222222222222");
            return new JsonWebTokenHandler().CreateToken(claims.ToJsonString(), Credentials());
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsoluteUri == Document)
            {
                Interlocked.Increment(ref MetadataReads);
                if (BeforeMetadata != null)
                    await BeforeMetadata(ct);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(DocumentOverride ?? JsonSerializer.Serialize(new
                    {
                        client_id = Document,
                        client_name = "Controlled client",
                        redirect_uris = new[] { Redirect },
                        token_endpoint_auth_method = "none",
                        grant_types = new[] { "authorization_code" }
                    }), Encoding.UTF8, "application/json")
                };
            }
            Assert.Equal(Authority + "/oauth2/v2.0/token", request.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            var common = Claims();
            var now = common["iat"]!.GetValue<long>();
            var credentials = Credentials();
            if (body["grant_type"] == "client_credentials")
            {
                Assert.Equal(Proxy, body["client_id"].ToString());
                Assert.Equal("seeded-workload-secret", body["client_secret"].ToString());
                Assert.Equal(ApplicationIdUri + "/.default", body["scope"].ToString());
                common["idtyp"] = "app";
                common["azp"] = Proxy;
                common["roles"] = new JsonArray("Mcp.Invoke");
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        access_token = new JsonWebTokenHandler().CreateToken(common.ToJsonString(), credentials),
                        token_type = "Bearer",
                        expires_in = 600
                    })
                };
            }
            var code = body["code"].ToString();
            var issued = codes.TryRemove(code, out var ticket);
            if (!issued)
                Assert.Equal("seeded-entra-code", code);
            var expected = issued ? ticket.Proxy : Proxy;
            Assert.Equal(expected, body["client_id"].ToString());
            Assert.Equal("seeded-entra-secret", body["client_secret"].ToString());
            Assert.Equal(issued ? ticket.Callback : BrowserCallback, body["redirect_uri"].ToString());
            Assert.Equal(issued ? ticket.Challenge : Challenge, Pkce(body["code_verifier"].ToString()));
            Interlocked.Increment(ref Exchanges);
            var user = common.DeepClone();
            user["iss"] = IdIssuer;
            user["aud"] = expected;
            user["nonce"] = issued ? ticket.Nonce : Nonce;
            common["exp"] = now + Lifetime;
            common["azp"] = expected;
            common["aud"] = issued ? ticket.Audience : Audience;
            common["scp"] = Scope;
            common["roles"] = new JsonArray("Operator");
            common["groups"] = new JsonArray("22222222-2222-4222-8222-222222222222");
            // Concurrent browser tabs must receive their own token pair. Only the
            // single-code fixtures inspect the captured tokens after the exchange.
            var access = new JsonWebTokenHandler().CreateToken(common.ToJsonString(), credentials);
            var identity = new JsonWebTokenHandler().CreateToken(user.ToJsonString(), credentials);
            if (!issued)
                (AccessToken, IdToken) = (access, identity);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { access_token = access, id_token = identity, token_type = "Bearer", expires_in = 600 })
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                key.Dispose();
            base.Dispose(disposing);
        }
    }

    private static void Configure(ExampleGraph graph, string database)
    {
        graph.Local();
        graph.Edit("policies/engineering", p => p["clientIds"] = new JsonArray(Proxy, OtherApplication, Api, WestProxy));
        graph.Proxies = ["127.0.0.1"];
        const string file = "portals/cloudflare-mcp.json";
        File.Copy(Path.Combine(graph.Root, "local", file), Path.Combine(graph.Root, file));
        graph.Edit("portals/cloudflare-mcp", portal =>
        {
            // Exercise the local registration with the existing role, group and workload fixtures.
            portal["policies"] = new JsonArray("engineering", "automation");
            portal["hosts"]!.AsArray().Add("local-alias.example.org");
            var clients = portal["clients"]!["registered"]!.AsArray();
            graph.Edit("clients/cli", c => c["redirectUris"] = new JsonArray(Redirect, WebRedirect, "http://127.0.0.1/callback", "http://localhost:37841/callback"));
            graph.Write("clients/document", JsonSerializer.SerializeToNode(new { clientId = Document, registration = "clientMetadata", redirectUris = new[] { Redirect } })!);
            clients.Add("document");
        });
        File.WriteAllText(Path.Combine(graph.Secrets, "proxy_secret"), "seeded-entra-secret");
        File.WriteAllText(Path.Combine(graph.Secrets, "oauth_database"), database);
        WriteCertificates(graph, 1);
    }

    private static void WriteCertificates(ExampleGraph graph, int days)
    {
        foreach (var name in new[] { "oauth_signing", "oauth_encryption" })
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddDays(days));
            File.WriteAllBytes(Path.Combine(graph.Secrets, name + ".pfx"), cert.Export(X509ContentType.Pfx));
        }
    }

    private static async Task<WebApplication> StartAsync(ExampleGraph graph, Provider provider, bool https = false,
        string endpoint = "", TimeProvider? time = null)
    {
        // These synthetic deployments share one dedicated database per test. Drain
        // the previous graph explicitly, exercising the same publication as operators.
        var deployment = graph.Load();
        if (deployment.Portals.Values.Any(p => p.OAuth != null))
        {
            if (graph.Published != null && graph.Published != deployment.Fingerprint)
            {
                foreach (var (host, stopping) in graph.Hosts)
                    if (!stopping.IsCancellationRequested)
                        await host.StopAsync(Ct);
                graph.Hosts.Clear();
                await PublishAsync(graph);
            }
            graph.Published = deployment.Fingerprint;
        }
        var app = Program.CreateApplication(["--environment", "Development", "--urls", https ? "https://127.0.0.1:0" : "http://127.0.0.1:0",
            "--Kestrel:Certificates:Default:Path", Path.Combine(graph.Secrets, "oauth_signing.pfx"),
            "--OTEL_EXPORTER_OTLP_ENDPOINT", endpoint, .. graph.Arguments], time);
        Assert.Empty(app.Services.GetServices<ILoggerProvider>());
        var config = new StaticConfigurationManager<OpenIdConnectConfiguration>(provider.Configuration());
        var portals = app.Services.GetRequiredService<Configuration.PortalConfiguration>().Portals;
        foreach (var portal in portals.Values.Where(p => p.OAuth != null).DistinctBy(p => p.Id))
        {
            app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("DirectEntra:" + portal.Id).ConfigurationManager = config;
            var options = app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("EntraSignIn:" + portal.Id);
            options.ConfigurationManager = config;
            options.Backchannel = new HttpClient(provider, disposeHandler: false);
        }
        var metadata = app.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("ClientMetadata");
        metadata.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = provider);
        await app.StartAsync(Ct);
        graph.Hosts.Add((app, app.Lifetime.ApplicationStopping));
        return app;
    }

    private static HttpClient Http(WebApplication app)
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(Assert.Single(app.Urls)),
            Timeout = TimeSpan.FromSeconds(10)
        };
        http.DefaultRequestHeaders.Host = Host;
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return http;
    }

    private static string Pkce(string verifier) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static Dictionary<string, string?> Request(string client = Client) => new()
    {
        ["client_id"] = client,
        ["redirect_uri"] = Redirect,
        ["response_type"] = "code",
        ["resource"] = Resource,
        ["scope"] = "mcp.access",
        ["state"] = State,
        ["code_challenge"] = Pkce(Verifier),
        ["code_challenge_method"] = "S256"
    };

    private static string Cookies(HttpResponseMessage response) =>
        string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Where(c => !c.EndsWith('=')));

    private static async Task<(string Path, string Cookies)> Begin(HttpClient first, Provider provider,
        string? client, string redirect = Redirect, string prefix = ApplicationIdUri)
    {
        var parameters = Request();
        parameters["client_id"] = client;
        parameters["redirect_uri"] = redirect;
        using var start = await first.GetAsync(client is null ? "/connections" :
            QueryHelpers.AddQueryString("/authorize", parameters), Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var location = start.Headers.Location!;
        Assert.Equal(Authority + "/oauth2/v2.0/authorize", location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        provider.BrowserCallback = query["redirect_uri"].ToString();
        Assert.Contains(provider.BrowserCallback, new[] { Callback, Origin + "signin-entra" });
        Assert.Equal(["openid", "profile", prefix + "/mcp.access"], query["scope"].ToString().Split(' '));
        Assert.False(query.ContainsKey("prompt"));
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal(Proxy, query["client_id"].ToString());
        Assert.DoesNotContain(State, location.AbsoluteUri);
        provider.Challenge = query["code_challenge"].ToString();
        Assert.NotEqual(Pkce(Verifier), provider.Challenge);
        provider.Nonce = query["nonce"].ToString();
        Assert.NotEmpty(provider.Nonce);
        return (new Uri(provider.BrowserCallback).AbsolutePath + "?code=seeded-entra-code&state=" + Uri.EscapeDataString(query["state"].ToString()), Cookies(start));
    }

    private static async Task<HttpResponseMessage> Send(HttpClient http, string path, string cookies,
        Dictionary<string, string>? form = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (cookies.Length > 0)
            request.Headers.Add("Cookie", cookies);
        if (form is not null)
        {
            request.Headers.Add("Origin", origin ?? Origin.TrimEnd('/'));
            request.Content = new FormUrlEncodedContent(form);
        }
        return await http.SendAsync(request, Ct);
    }

    private async Task<(string Csrf, string Cookie)> Wizard(string client = Client, string redirect = Redirect)
    {
        var callback = await Begin(first, provider, client, redirect);
        using var wizard = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.OK, wizard.StatusCode);
        Assert.Null(wizard.Headers.Location);
        var html = await wizard.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Authorize MCPGateway", html);
        Assert.Contains("Finish", html);
        Assert.DoesNotContain("seeded-", html);
        Assert.DoesNotContain(provider.AccessToken!, html);
        var csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.True(wizard.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", Assert.Single(wizard.Headers.GetValues("Referrer-Policy")));
        return (csrf, Cookies(wizard));
    }

    private Task<HttpResponseMessage> Finish((string Csrf, string Cookie) wizard, string action = "finish") =>
        Send(first, "/finish", wizard.Cookie, new() { ["action"] = action, ["csrf"] = wizard.Csrf });

    private async Task<WebApplication> BrowserEndpoints(IndependentProvider? oauth = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(Path.Combine(graph.Secrets, "oauth_signing.pfx"))));
        var endpoints = builder.Build();
        endpoints.MapGet("/" + Tenant + "/oauth2/v2.0/authorize", (HttpRequest request) =>
        {
            Assert.Equal(0, request.Headers.Cookie.Count);
            Assert.Equal(0, request.Headers.Referer.Count);
            if (request.Query["redirect_uri"] == SharedReturn)
            {
                var proxy = request.Query["client_id"].ToString();
                var audience = proxy == Proxy ? Api : WestApi;
                Assert.Equal($"openid profile api://{audience}/mcp.access", request.Query["scope"].ToString());
                var code = provider.Issue(request.Query["code_challenge"].ToString(),
                    request.Query["nonce"].ToString(), proxy, audience, SharedReturn);
                return Results.Redirect(SharedReturn + "?code=" + code + "&state=" + request.Query["state"]);
            }
            provider.BrowserCallback = request.Query["redirect_uri"].ToString();
            Assert.Contains(provider.BrowserCallback, new[] { Callback, Origin + "signin-entra" });
            provider.Nonce = request.Query["nonce"];
            provider.Challenge = request.Query["code_challenge"];
            return Results.Redirect(QueryHelpers.AddQueryString(provider.BrowserCallback + "?code=seeded-entra-code", "state",
                request.Query["state"].ToString()));
        });
        endpoints.MapGet("/return", () => Results.Text("Client received the result"));
        if (oauth != null)
            endpoints.MapGet("/authorize", (HttpRequest request) =>
            {
                Assert.Equal(0, request.Headers.Cookie.Count);
                Assert.Equal(0, request.Headers.Referer.Count);
                return Results.Redirect(oauth.Accept(new Uri(BackendAuthorize + request.QueryString)));
            });
        await endpoints.StartAsync(Ct);
        return endpoints;
    }

    private static Task<IBrowser> Browser(IPlaywright playwright, WebApplication portal, WebApplication endpoints)
    {

        // Route all HTTPS origins to loopback while retaining browser-generated
        // cookies, Origin and Referer headers throughout the real redirect chain.
        var appPort = new Uri(Assert.Single(portal.Urls)).Port;
        var testPort = new Uri(Assert.Single(endpoints.Urls)).Port;
        return playwright.Chromium.LaunchAsync(new()
        {
            Channel = Environment.GetEnvironmentVariable("MCPGATEWAY_BROWSER_CHANNEL")
                ?? Environment.GetEnvironmentVariable("MCPKOSKINO_BROWSER_CHANNEL") ?? "chrome",
            Args = ["--no-proxy-server", $"--host-resolver-rules=MAP {Host} 127.0.0.1:{appPort}, " +
                $"MAP {SharedHost} 127.0.0.1:{appPort}, MAP west.example.org 127.0.0.1:{appPort}, MAP login.microsoftonline.com 127.0.0.1:{testPort}, MAP client.example.org 127.0.0.1:{testPort}, MAP login.example.org 127.0.0.1:{testPort}, MAP * ~NOTFOUND"]
        });
    }

    [Fact]
    public async Task BackendBrowserCompletesTheProviderRedirectBeforeIssuingACode()
    {
        BackendGraph();
        await using var portal = await StartAsync(graph, provider, https: true);
        using var oauth = new IndependentProvider();
        oauth.Attach(portal);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, portal, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        page.SetDefaultTimeout(10000);
        var parameters = Request();
        parameters["redirect_uri"] = WebRedirect;
        await page.GotoAsync(QueryHelpers.AddQueryString(Origin + "authorize", parameters));
        await page.GetByRole(AriaRole.Button, new() { Name = "Allow and connect" }).ClickAsync();
        await page.WaitForURLAsync(Origin + "connections/complete/*");
        Assert.DoesNotContain("seeded-", await page.ContentAsync());
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
        Assert.Equal(1, oauth.Exchanges);
        await page.GetByRole(AriaRole.Button, new() { Name = "Finish" }).ClickAsync();
        await page.WaitForURLAsync(WebRedirect + "?*");
        Assert.DoesNotContain("seeded-independent", page.Url);
        Assert.True(QueryHelpers.ParseQuery(new Uri(page.Url).Query).ContainsKey("code"));
        Assert.True((await SearchGrant(portal).ReadAsync(Ct))!.Approved);
    }

    [Fact]
    public async Task BrowserPostsCanonicalOriginWithoutDisclosingSignInParameters()
    {
        await using var portal = await StartAsync(graph, provider, https: true);
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, portal, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        page.SetDefaultTimeout(10000);
        foreach (var action in new[] { "Finish", "Cancel" })
        {
            var parameters = Request();
            parameters["redirect_uri"] = WebRedirect;
            var response = await page.GotoAsync(QueryHelpers.AddQueryString(Origin + "authorize", parameters));
            Assert.Equal(200, response!.Status);
            Assert.StartsWith(Callback, page.Url);
            var submission = await page.RunAndWaitForRequestAsync(
                () => page.GetByRole(AriaRole.Button, new() { Name = action }).ClickAsync(), Origin + "finish");
            Assert.Equal(Origin.TrimEnd('/'), await submission.HeaderValueAsync("origin"));
            Assert.Equal(Origin, await submission.HeaderValueAsync("referer"));
            await page.WaitForURLAsync(WebRedirect + "?*");
            var callback = await submission.RedirectedTo!.HeaderValueAsync("referer");
            Assert.Null(callback);

            var query = QueryHelpers.ParseQuery(new Uri(page.Url).Query);
            Assert.Equal(State, query["state"].ToString());
            Assert.Equal(Origin, query["iss"].ToString());
            if (action == "Finish")
            {
                Assert.False(query.ContainsKey("error"));
                Assert.NotEmpty(Assert.Single(query["code"])!);
            }
            else
            {
                Assert.False(query.ContainsKey("code"));
                Assert.Equal("access_denied", query["error"].ToString());
            }
        }
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
        await page.GotoAsync(Origin + "connections");
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel sign-in cli" }).ClickAsync();
        await page.GetByText("Signed out of this portal session.", new() { Exact = false }).WaitForAsync();
        Assert.Equal("revoked", await Sql("""SELECT "Status" FROM "OpenIddictAuthorizations" """));
        Assert.Equal("revoked", await Sql("""SELECT "Status" FROM "OpenIddictTokens" """));
    }

    [Fact]
    public async Task DeploymentRotatesCertificatesAndProxySecretAcrossReplicas()
    {
        var retained = await Redeem(first, await Code());
        var pending = await Code();
        await Task.WhenAll(one.StopAsync(Ct), two.StopAsync(Ct));
        foreach (var name in new[] { "oauth_signing", "oauth_encryption" })
            File.Move(Path.Combine(graph.Secrets, name + ".pfx"), Path.Combine(graph.Secrets, name + "_previous.pfx"));
        WriteCertificates(graph, 2);
        File.WriteAllText(Path.Combine(graph.Secrets, "proxy_secret"), "seeded-successor-secret");

        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        foreach (var host in new[] { a, b })
        {
            var options = host.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>();
            Assert.Equal("seeded-successor-secret", options.Get("EntraSignIn:cloudflare-mcp").ClientSecret);
        }
        using var left = Http(a);
        using var right = Http(b);
        await List(right, retained, HttpStatusCode.OK);
        var fresh = await Redeem(left, pending);
        await List(right, fresh, HttpStatusCode.OK);
        using var revoked = await Revoke(right, retained);
        await List(left, retained, HttpStatusCode.Unauthorized);
        await List(left, fresh, HttpStatusCode.OK);
    }

    private async Task<string> Code(string client = Client)
    {
        using var finish = await Finish(await Wizard(client));
        Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);
        var location = finish.Headers.Location!;
        Assert.Equal(Redirect, location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(Origin, query["iss"].ToString());
        Assert.Equal(State, query["state"].ToString());
        Assert.Equal(3, query.Count);
        return query["code"].ToString();
    }

    private static Dictionary<string, string> Redemption(string code, string client = Client) => new()
    {
        ["client_id"] = client,
        ["redirect_uri"] = Redirect,
        ["code"] = code,
        ["grant_type"] = "authorization_code",
        ["resource"] = Resource,
        ["code_verifier"] = Verifier
    };

    private static async Task<string> Redeem(HttpClient http, string code, string client = Client,
        string redirect = Redirect, string resource = Resource)
    {
        var parameters = Redemption(code, client);
        parameters["redirect_uri"] = redirect;
        parameters["resource"] = resource;
        using var response = await http.PostAsync("/token", new FormUrlEncodedContent(parameters), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.DoesNotContain("seeded-", body);
        Assert.DoesNotContain(code, body);
        var token = JsonNode.Parse(body)!;
        Assert.False(token.AsObject().ContainsKey("refresh_token"));
        Assert.False(token.AsObject().ContainsKey("id_token"));
        Assert.Equal("Bearer", token["token_type"]!.ToString());
        Assert.Equal("mcp.access", token["scope"]?.ToString());
        Assert.InRange((int)token["expires_in"]!, 1, 600);
        var value = token["access_token"]!.ToString();
        Assert.Matches("^[a-zA-Z0-9_-]{43}$", value);
        return value;
    }

    private static async Task List(HttpClient http, string token, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("MCP-Method", "tools/list");
        request.Headers.Add("Authorization", "Bearer " + token);
        request.Content = new StringContent("""
            {"jsonrpc":"2.0","id":13,"method":"tools/list","params":{"_meta":{
                "io.modelcontextprotocol/protocolVersion":"2026-07-28",
                "io.modelcontextprotocol/clientCapabilities":{}}}}
            """, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, Ct);
        Assert.Equal(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(token, body + response.Headers);
        if (expected == HttpStatusCode.ServiceUnavailable)
        {
            Assert.Null(response.Headers.Location);
            Assert.Empty(response.Headers.WwwAuthenticate);
        }
        if (expected == HttpStatusCode.Unauthorized)
            Assert.Contains("invalid_token", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        if (expected == HttpStatusCode.OK)
            Assert.Contains("\"tools\":[]", body);
        else
            Assert.Empty(body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://api.example.org")]
    [InlineData("https://api-v2.example.org/portal/v2")]
    public async Task EntraScopePrefixDefaultsToResourceAndAppliesToBothBrowserFlows(string? prefix)
    {
        graph.Edit("entra/local", portal =>
        {
            var oauth = portal["proxy"]!.AsObject();
            if (prefix is null)
                oauth.Remove("applicationIdUri");
            else
                oauth["applicationIdUri"] = prefix;
        });
        Assert.Equal(0, await Program.Main(["--validate", .. graph.Arguments]));
        await using var app = await StartAsync(graph, provider);
        using var http = Http(app);
        _ = await Begin(http, provider, Client, prefix: prefix ?? Resource);
        _ = await Begin(http, provider, null, prefix: prefix ?? Resource);
    }

    [Fact]
    public async Task MalformedApplicationIdUriFailsValidationAndReadiness()
    {
        graph.Edit("entra/local", portal => portal["proxy"]!["applicationIdUri"] = "api://seeded-malformed");
        Assert.Equal(1, await Program.Main(["--validate", .. graph.Arguments]));
        await using var app = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]);
        await app.StartAsync(Ct);
        using var http = Http(app);
        using var ready = await http.GetAsync("/health/ready", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var message = await ready.Content.ReadAsStringAsync(Ct);
        Assert.Contains("applicationIdUri", message);
        Assert.DoesNotContain("seeded-", message);
    }

    [Theory]
    [InlineData(ApplicationIdUri)]
    [InlineData("66666666-6666-4666-8666-666666666666")]
    public async Task ScopeIdentifierNeverAddsAnAudience(string audience)
    {
        provider.Audience = audience;
        var callback = await Begin(first, provider, Client);
        using var denied = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        await List(first, provider.AccessToken!, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task BrowserAndReferenceFlowCanMoveBetweenReplicas()
    {
        // Match the M11d key-ring discriminator even when every replica uses the new branding.
        Assert.Equal("MCPKoskino", one.Services.GetRequiredService<IOptions<DataProtectionOptions>>()
            .Value.ApplicationDiscriminator);
        var code = await Code();
        var access = await Redeem(second, code);
        await List(first, access, HttpStatusCode.OK);
        await List(second, provider.AccessToken!, HttpStatusCode.OK);
        await one.StopAsync(Ct);
        await two.StopAsync(Ct);

        await using var restarted = await StartAsync(graph, provider);
        using var fresh = Http(restarted);
        await List(fresh, access, HttpStatusCode.OK);
        Assert.Equal(2L, await Sql("""SELECT count(*) FROM "OpenIddictApplications" """));
        Assert.Equal(2L, await Sql("""SELECT count(*) FROM "__EFMigrationsHistory" """));
        Assert.Equal(1L, await Sql("""SELECT count(*) FROM "OpenIddictAuthorizations" """));
        var persisted = (string)(await Sql("""
            SELECT string_agg(row_to_json(t)::text, '') FROM "OpenIddictTokens" t
            """))!;
        foreach (var secret in new[] { code, access, provider.AccessToken!, Verifier, State, "99999999-9999" })
            Assert.DoesNotContain(secret, persisted);
        var keyRing = (string)(await Sql("""SELECT "Xml" FROM "DataProtectionKeys" LIMIT 1"""))!;
        Assert.Contains("EncryptedData", keyRing);
    }

    [Fact]
    public async Task DiscoveryAndBothRegistrationPathsUseCanonicalOrigins()
    {
        first.DefaultRequestHeaders.Host = "local-alias.example.org";
        foreach (var suffix in new[] { "", "/mcp" })
        {
            var metadata = await first.GetFromJsonAsync<JsonObject>("/.well-known/oauth-protected-resource" + suffix, Ct);
            Assert.Equal(Resource, metadata!["resource"]!.ToString());
            Assert.Equal(Origin, metadata["authorization_servers"]![0]!.ToString());
            Assert.Equal("mcp.access", metadata["scopes_supported"]![0]!.ToString());
        }
        var issuer = await first.GetFromJsonAsync<JsonObject>("/.well-known/oauth-authorization-server", Ct);
        Assert.Equal(Origin, issuer!["issuer"]!.ToString());
        Assert.Equal(Origin + "authorize", issuer["authorization_endpoint"]!.ToString());
        Assert.Equal(Origin + "token", issuer["token_endpoint"]!.ToString());
        Assert.Equal(Origin + "revoke", issuer["revocation_endpoint"]!.ToString());
        Assert.True((bool)issuer["client_id_metadata_document_supported"]!);
        Assert.False(issuer.ContainsKey("registration_endpoint"));
        Assert.Equal("S256", Assert.Single(issuer["code_challenge_methods_supported"]!.AsArray())!.ToString());
        first.DefaultRequestHeaders.Host = Host;
        var token = await Redeem(second, await Code(Document), Document);
        await List(first, token, HttpStatusCode.OK);
        Assert.True(provider.MetadataReads > 0);
    }

    [Fact]
    public async Task FixedLocalhostCallbackRequiresPreRegistrationAndExactPortOnBothLegs()
    {
        const string callback = "http://localhost:37841/callback";
        foreach (var redirect in new[] { "http://localhost/callback", "http://localhost:37842/callback",
            "http://localhost:37841/callback/", "http://other.localhost:37841/callback", "http://localhost.:37841/callback" })
        {
            var parameters = Request();
            parameters["redirect_uri"] = redirect;
            using var invalid = await first.GetAsync(QueryHelpers.AddQueryString("/authorize", parameters), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Null(invalid.Headers.Location);
        }
        foreach (var redirect in new[] { callback, "http://localhost:37842/callback", "http://127.0.0.1:37841/callback" })
        {
            using var finish = await Finish(await Wizard(redirect: callback));
            var location = finish.Headers.Location!;
            Assert.Equal(callback, location.GetLeftPart(UriPartial.Path));
            var redemption = Redemption(QueryHelpers.ParseQuery(location.Query)["code"].ToString());
            redemption["redirect_uri"] = redirect;
            using var response = await Send(second, "/token", "", redemption);
            Assert.Equal(redirect == callback ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task RejectsUntrustedOrAmbiguousRequestsBeforeRedirection()
    {
        foreach (var (key, value) in new[]
        {
            ("client_id", "https://127.0.0.1/metadata"), ("redirect_uri", "http://127.0.0.1:38081/wrong"),
            ("redirect_uri", "http://localhost:38081/return"), ("redirect_uri", "https://other.example.org/return"),
            ("redirect_uri", Redirect + "#fragment"), ("scope", "openid"), ("resource", Origin), ("resource", ApplicationIdUri),
            ("state", ""), ("code_challenge_method", "plain"), ("code_challenge", "short")
        })
        {
            var request = Request();
            request[key] = value;
            using var response = await first.GetAsync(QueryHelpers.AddQueryString("/authorize", request), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
        Assert.Equal(0, provider.MetadataReads);
        var url = QueryHelpers.AddQueryString("/authorize", Request(Document));
        foreach (var invalid in new[]
        {
            "{}", "{", """{"client_id":"wrong","client_name":"name","redirect_uris":["http://127.0.0.1:38081/return"],"token_endpoint_auth_method":"none"}""",
            """{"client_id":"https://client.example.org/oauth.json","client_name":"name","redirect_uris":["https://other.example.org/return"],"token_endpoint_auth_method":"none"}""",
            """{"client_id":"https://client.example.org/oauth.json","client_name":"name","redirect_uris":["http://127.0.0.1:38081/return"],"token_endpoint_auth_method":"client_secret_basic"}"""
        })
        {
            provider.DocumentOverride = invalid;
            using var response = await first.GetAsync(url, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
        Assert.Equal(5, provider.MetadataReads);
    }

    [Fact]
    public async Task CallbackRequiresBoundBrowserIssuerNonceAndPolicy()
    {
        var callback = await Begin(first, provider, Client);
        var payload = (string)(await Sql("""SELECT "Payload" FROM "Interactions" """))!;
        Assert.DoesNotContain(State, payload);
        Assert.DoesNotContain(Pkce(Verifier), payload);
        using var foreign = await Send(second, callback.Path, "");
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.Equal(0, provider.Exchanges);
        using var wizard = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.OK, wizard.StatusCode);
        using var replayed = await Send(first, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
        Assert.Equal(1, provider.Exchanges);

        callback = await Begin(first, provider, Client);
        using var mismatch = await Send(second, callback.Path + "&iss=https://other.example.org/", callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        callback = await Begin(first, provider, Client);
        provider.IdIssuer = "https://other.example.org/";
        using var wrong = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        provider.IdIssuer = Issuer;
        callback = await Begin(first, provider, Client);
        provider.Nonce = "wrong";
        using var nonce = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, nonce.StatusCode);
        provider.Scope = "insufficient";
        callback = await Begin(first, provider, Client);
        using var denied = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
    }

    [Fact]
    public async Task ExpiryCancellationAndCrossTabMixupsCannotIssueCodes()
    {
        var callback = await Begin(first, provider, Client);
        using var refused = await Send(first, callback.Path.Replace("code=seeded-entra-code", "error=access_denied"), callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var afterRefusal = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, afterRefusal.StatusCode);
        callback = await Begin(first, provider, Client);
        await Sql("""UPDATE "Interactions" SET "ExpiresAt" = now() - interval '1 minute' """);
        using var expired = await Send(second, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(0, provider.Exchanges);
        var tab = await Wizard();
        var other = await Wizard();
        using var mixed = await Finish((tab.Csrf, other.Cookie));
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        foreach (var origin in new[] { "null", "https://foreign.example.org" })
        {
            using var invalid = await Send(first, "/finish", tab.Cookie,
                new() { ["action"] = "finish", ["csrf"] = tab.Csrf }, origin);
            Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
        }
        using var cancelled = await Finish(tab, "cancel");
        Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
        var response = QueryHelpers.ParseQuery(cancelled.Headers.Location!.Query);
        Assert.Equal("access_denied", response["error"].ToString());
        Assert.False(response.ContainsKey("code"));
        using var replay = await Finish(tab);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        await Sql("""UPDATE "Interactions" SET "ExpiresAt" = now() - interval '1 minute' """);
        using var late = await Finish(other);
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Equal(0L, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
    }

    [Fact]
    public async Task CodeIsBoundToClientResourceRedirectAndVerifierAndRedeemableOnlyOnce()
    {
        foreach (var (name, value) in new[]
        {
            ("client_id", Document), ("resource", "https://west.example.org/mcp"), ("resource", ApplicationIdUri),
            ("redirect_uri", "http://127.0.0.1:38082/return"), ("code_verifier", Verifier + "wrong")
        })
        {
            var form = Redemption(await Code());
            form[name] = value;
            using var response = await second.PostAsync("/token", new FormUrlEncodedContent(form), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("access_token", body);
            Assert.DoesNotContain("seeded-", body);
        }
        var code = await Code();
        _ = await Redeem(second, code);
        using var replay = await first.PostAsync("/token", new FormUrlEncodedContent(Redemption(code)), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task ConcurrentRedemptionAcrossReplicasIssuesAtMostOneTokenAndNeverLeaksDiagnostics()
    {
        Assert.Equal("Development", one.Environment.EnvironmentName);
        Assert.Equal("Development", two.Environment.EnvironmentName);
        for (var trial = 0; trial < 20; trial++)
        {
            var code = await Code();
            var requests = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var results = new[] { Race(first), Race(second) };
            requests.SetResult();
            var statuses = await Task.WhenAll(results);
            Assert.Single(statuses, status => status == HttpStatusCode.OK);
            Assert.Single(statuses, status => status == HttpStatusCode.BadRequest);

            async Task<HttpStatusCode> Race(HttpClient client)
            {
                await requests.Task;
                using var response = await Send(client, "/token", "session=seeded-race-cookie", Redemption(code));
                var body = await response.Content.ReadAsStringAsync(Ct);
                var output = response.Headers + body;
                Assert.DoesNotContain("seeded-", output);
                Assert.DoesNotContain(code, output);
                Assert.DoesNotContain("Exception", output);
                Assert.True(response.Headers.CacheControl!.NoStore);
                if (response.IsSuccessStatusCode)
                    Assert.NotEmpty(JsonNode.Parse(body)!["access_token"]!.ToString());
                else
                {
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    Assert.Equal("invalid_grant", JsonNode.Parse(body)!["error"]!.ToString());
                    Assert.DoesNotContain("access_token", body);
                }
                return response.StatusCode;
            }
        }
        // Each authorization must have exactly two entries, one code and one access token.
        Assert.Equal(20L, await Sql("""
            SELECT count(*) FROM (
                SELECT "AuthorizationId" FROM "OpenIddictTokens"
                GROUP BY "AuthorizationId" HAVING count(*) = 2 AND count(DISTINCT "Type") = 2
            ) AS pairs
            """));
    }

    [Fact]
    public async Task CredentialsAreNotInterchangeable()
    {
        var code = await Code();
        var direct = one.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("DirectEntra:cloudflare-mcp");
        var calls = 0;
        var receive = direct.Events.OnMessageReceived;
        direct.Events.OnMessageReceived = context =>
        {
            calls++;
            return receive(context);
        };
        await List(first, code, HttpStatusCode.Unauthorized);
        Assert.Equal(0, calls);
        var reference = await Redeem(second, code);
        await List(first, provider.IdToken!, HttpStatusCode.Unauthorized);
        await List(first, reference + ".a.b", HttpStatusCode.Unauthorized);
        await List(first, new string('A', 43), HttpStatusCode.Unauthorized);
        await List(first, reference, HttpStatusCode.OK);
        Assert.Equal(2, calls);
        using var response = await first.PostAsync("/token", new FormUrlEncodedContent(Redemption(reference)), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MCPGateway.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed class RoutingTests : IDisposable
{
    private readonly ExampleGraph graph = new();
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    public void Dispose() => graph.Dispose();

    private WebApplication CreateHost()
    {
        var app = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]);
        // Only tests expose the resolved portal and public URL.
        app.MapGet("/route", (HttpContext context) =>
        {
            var portal = context.Features.GetRequiredFeature<PortalDefinition>();
            return $"{portal.Id} {portal.Resource} {context.Request.Scheme}://{context.Request.Host}";
        });
        return app;
    }

    private static HttpClient Client(WebApplication app, HttpClientHandler? handler = null) =>
        new(handler ?? new HttpClientHandler()) { BaseAddress = new Uri(Assert.Single(app.Urls)), Timeout = TimeSpan.FromSeconds(5) };

    private static async Task<HttpResponseMessage> Route(HttpClient client, string host, string? forwarded = null,
        string? scheme = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/route");
        request.Headers.Host = host;
        request.Headers.Add("Forwarded", "host=west.example.org;proto=https");
        request.Headers.Add("X-Forwarded-Prefix", "/untrusted");
        if (forwarded is not null)
            request.Headers.Add("X-Forwarded-Host", forwarded);
        if (scheme is not null)
            request.Headers.Add("X-Forwarded-Proto", scheme);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        return await client.SendAsync(request, Cancellation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrustedEdgeTerminatesTlsAndPreservesCanonicalIdentity(bool omitted)
    {
        graph.OmitProxies = omitted;
        graph.Proxies = ["127.0.0.1"];
        await using var app = CreateHost();
        await app.StartAsync(Cancellation);
        using var client = Client(app);
        using var east = await Route(client, "ingress", "ALIAS.example.org:443", "https", "https://east.example.org");
        Assert.Equal("east https://east.example.org/mcp https://east.example.org", await east.Content.ReadAsStringAsync(Cancellation));
        using var west = await Route(client, "west.example.org", scheme: "https");
        Assert.Equal("west https://west.example.org/mcp https://west.example.org", await west.Content.ReadAsStringAsync(Cancellation));
        using var unknown = await Route(client, "east.example.org", "unknown.example.org", "https");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var hosts = await Route(client, "ingress", "east.example.org,west.example.org", "https");
        Assert.Equal(HttpStatusCode.BadRequest, hosts.StatusCode);
        foreach (var (host, scheme) in new[] { ("", "https"), ("west.example.org", ""), ("west.example.org", "ftp") })
        {
            using var invalid = await Route(client, "ingress", host, scheme);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var schemes = await Route(client, "ingress", "east.example.org", "http,https");
        Assert.Equal(HttpStatusCode.BadRequest, schemes.StatusCode);
        foreach (var origin in new[] { "null", "http://east.example.org", "https://east.example.org/", "https://west.example.org",
            "https://east.example.org.evil", "https://east.example.org,https://west.example.org" })
        {
            using var refused = await Route(client, "ingress", "east.example.org", "https", origin);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UntrustedForwardingCannotUpgradeHttpOrSupplyAnAuthority(bool empty)
    {
        graph.Proxies = empty ? [] : ["192.0.2.10"];
        await using var app = CreateHost();
        await app.StartAsync(Cancellation);
        using var client = Client(app);
        using var unknown = await Route(client, "unknown.example.org", "west.example.org", "https");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var insecure = await Route(client, "east.example.org", "west.example.org", "https");
        Assert.Equal(HttpStatusCode.BadRequest, insecure.StatusCode);
    }

    [Theory]
    [InlineData("Origin", 403)]
    [InlineData("X-Forwarded-Host", 400)]
    [InlineData("X-Forwarded-Proto", 400)]
    public async Task EmptyDuplicateHeaderLinesCannotSelectAPortal(string duplicate, int status)
    {
        graph.Proxies = ["127.0.0.1"];
        await using var app = CreateHost();
        await app.StartAsync(Cancellation);

        // Write HTTP/1.1 directly to prevent HttpClient from coalescing separate header lines.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(Assert.Single(app.Urls)).Port, timeout.Token);
        await using var stream = client.GetStream();
        var request = "GET /route HTTP/1.1\r\nHost: ingress\r\nConnection: close\r\n" +
            "X-Forwarded-Host: east.example.org\r\nX-Forwarded-Proto: https\r\n" +
            $"Origin: https://east.example.org\r\n{duplicate}:\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
        using var reader = new StreamReader(stream);
        var response = await reader.ReadToEndAsync(timeout.Token);
        Assert.StartsWith($"HTTP/1.1 {status} ", response);
        Assert.DoesNotContain("east.example.org", response);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectTlsUsesTransportSchemeAndOnlyTrustedForwarding(bool omitted)
    {
        graph.OmitProxies = omitted;
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        await using var app = CreateHost();
        app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(certificate));
        await app.StartAsync(Cancellation);
        using var client = Client(app, new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => certificate.Equals(peer)
        });
        using var forwarded = await Route(client, "east.example.org", "west.example.org");
        Assert.StartsWith(omitted ? "west " : "east ", await forwarded.Content.ReadAsStringAsync(Cancellation));
        using var east = await Route(client, "east.example.org", "west.example.org", "http");
        if (omitted)
        {
            Assert.Equal(HttpStatusCode.BadRequest, east.StatusCode);
            return;
        }
        Assert.Equal("east https://east.example.org/mcp https://east.example.org", await east.Content.ReadAsStringAsync(Cancellation));
        foreach (var host in new[] { "evil.example.org", "east.example.org:8443", "east.example.org.evil", "east.example.org." })
        {
            using var unknown = await Route(client, host, "west.example.org", "https");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
    }

    [Fact]
    public async Task InvalidGraphsFailValidationAndReadinessOnlyAfterRestart()
    {
        Assert.Equal(0, await Program.Main(["--validate", .. graph.Arguments]));
        await using (var app = CreateHost())
        {
            await app.StartAsync(Cancellation);
            using var client = Client(app);
            graph.Edit("portals/east", f => f["policies"]![0] = "seeded-policy");
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", Cancellation));
            await app.StopAsync(Cancellation);
        }

        await AssertUnavailable("portals[0].policies");
    }

    [Theory]
    [InlineData(false, "backends[1]")]
    [InlineData(true, "backends[1].auth")]
    public async Task InvalidPropertyNamesDoNotAbortStartup(bool nested, string location)
    {
        var path = Path.Combine(graph.Root, "backends", "search.json");
        graph.Edit("backends/search", backend => (nested ? backend["auth"]! : backend)["seeded-name"] = true);
        File.WriteAllText(path, File.ReadAllText(path).Replace("seeded-name", @"\uD800"));
        await AssertUnavailable(location + ": malformed property name");
    }

    private async Task AssertUnavailable(string location)
    {
        Assert.Equal(1, await Program.Main(["--validate", .. graph.Arguments]));
        await using var restarted = CreateHost();
        await restarted.StartAsync(Cancellation);
        using var after = Client(restarted);
        Assert.Equal("MCPGateway live", await after.GetStringAsync("/health/live", Cancellation));
        using var ready = await after.GetAsync("/health/ready", Cancellation);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var failure = await ready.Content.ReadAsStringAsync(Cancellation);
        Assert.StartsWith(location, failure);
        Assert.DoesNotContain("Exception", failure);
        Assert.DoesNotContain("seeded-", failure);
        using var unavailable = await Route(after, "east.example.org");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    }
}

using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

// Only the synthetic MCP POST route, with no affinity, redirects, automatic replay or cookies.
internal sealed class ReplicaBalancer(string certificate, HttpClient left, HttpClient right) : IAsyncDisposable
{
    private readonly WebApplication edge = Create(certificate);
    private readonly X509Certificate2 pin = X509CertificateLoader.LoadPkcs12FromFile(certificate, null,
        X509KeyStorageFlags.EphemeralKeySet);
    internal int Requests;
    private static WebApplication Create(string path)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
            server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(path)));
        return builder.Build();
    }

    internal async Task<HttpClient> StartAsync()
    {
        edge.MapPost("/mcp", async context =>
        {
            var ct = context.RequestAborted;
            var target = Interlocked.Increment(ref Requests) % 2 == 1 ? left : right;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StreamContent(context.Request.Body)
            };
            request.Content.Headers.ContentType = new("application/json");
            foreach (var header in context.Request.Headers)
                if (header.Key is "Accept" or "Authorization" || header.Key.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            using var response = await target.SendAsync(request, ct);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            if (response.Headers.RetryAfter != null)
                context.Response.Headers.RetryAfter = response.Headers.RetryAfter.ToString();
            await response.Content.CopyToAsync(context.Response.Body, ct);
        });
        await edge.StartAsync(TestContext.Current.CancellationToken);
        return new HttpClient(new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => pin.Equals(peer)
        })
        { BaseAddress = new Uri(Assert.Single(edge.Urls)), Timeout = TimeSpan.FromSeconds(15) };
    }

    public async ValueTask DisposeAsync()
    {
        await edge.DisposeAsync();
        pin.Dispose();
    }
}

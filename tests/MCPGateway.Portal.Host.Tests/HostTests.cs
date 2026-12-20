using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed class HostTests
{
    [Fact]
    public async Task UnexpectedFailuresAreOpaqueEvenInDevelopment()
    {
        var ct = TestContext.Current.CancellationToken;
        using var graph = new ExampleGraph();
        graph.Edit("defaults", f => f["trustedProxies"] = new System.Text.Json.Nodes.JsonArray("127.0.0.1"));
        await using var app = Program.CreateApplication(["--environment", "Development",
            "--urls", "http://127.0.0.1:0", .. graph.Arguments]);
        app.MapGet("/failure", () => Task.FromException(new Exception("seeded-exception")));
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
        client.DefaultRequestHeaders.Host = "east.example.org";
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("Cookie", "session=seeded-cookie");
        client.DefaultRequestHeaders.Add("Authorization", "Bearer seeded-token");
        using var failure = await client.GetAsync("/failure?code=seeded-code", ct);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Empty(await failure.Content.ReadAsStringAsync(ct));
        Assert.DoesNotContain("seeded-", failure.Headers.ToString());
    }

    [Fact]
    public async Task KestrelServesOnlyBoundedProbesAndStopsCleanly()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var cancellation = timeout.Token;
        using var graph = new ExampleGraph();
        await using var app = Program.CreateApplication(["--urls", "http://127.0.0.1:0", .. graph.Arguments]);
        Assert.Empty(app.Services.GetServices<ILoggerProvider>());

        await app.StartAsync(cancellation);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
            client.DefaultRequestHeaders.Add("Authorization", "Bearer seeded-header");
            client.DefaultRequestHeaders.Add("Cookie", "session=seeded-cookie");

            Assert.Equal("MCPGateway live", await client.GetStringAsync("/health/live?code=seeded-code", cancellation));
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", cancellation));
            using var unknown = await client.GetAsync("/mcp", cancellation);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        finally
        {
            await app.StopAsync(cancellation);
        }

        Assert.True(app.Lifetime.ApplicationStopped.IsCancellationRequested);
    }
}

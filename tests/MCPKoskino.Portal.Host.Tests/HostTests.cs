using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed class HostTests
{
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

            Assert.Equal("MCPKoskino live", await client.GetStringAsync("/health/live?code=seeded-code", cancellation));
            Assert.Equal("MCPKoskino ready", await client.GetStringAsync("/health/ready", cancellation));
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

using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    [Fact]
    public async Task AdmissionProtectsAnotherCallerAndBackendAndDrainsActiveCalls()
    {
        AddBackend("healthy", "ok", "search");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new WireBackend();
        target.Intercept = async (message, http, _) =>
        {
            if (message.Method == "tools/call" && message.Headers["Authorization"] == "Bearer seeded-credential")
                await release.Task.WaitAsync(http.RequestAborted);
            return false;
        };
        await using var portal = await StartCatalog(target, "search", "healthy");
        using var client = BackendHttp(portal);
        var tokens = new[] { Token(), Token(), Token() };
        var work = Enumerable.Range(0, 16).Select(i =>
            WireBackend.SendAsync(client, tokens[i % 2], "find__search")).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            while (target.Calls.Count() != 16)
                await Task.Delay(10, timeout.Token);

            // An exhausted principal cannot use another backend. A different principal can.
            await WireBackend.SendAsync(client, tokens[0], "ok__search", expected: HttpStatusCode.TooManyRequests);
            await WireBackend.SendAsync(client, tokens[2], "find__search", expected: HttpStatusCode.TooManyRequests);
            Assert.Equal(["ok__search"], Names(await WireBackend.SendAsync(client, tokens[2])));
            Assert.NotNull((await WireBackend.SendAsync(client, tokens[2], "ok__search"))["result"]);
            Assert.Equal("MCPGateway ready", await client.GetStringAsync("/health/ready", Cancellation));
            Assert.Equal(17, target.Calls.Count());
            var stopping = portal.StopAsync(Cancellation);
            Assert.True(portal.Lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.False(stopping.IsCompleted);
            release.SetResult();
            Assert.All(await Task.WhenAll(work), result => Assert.NotNull(result["result"]));
            await stopping;
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AdmissionRejectsOversizeBeforeAuthentication()
    {
        using var client = BackendHttp(app);
        using var body = new ByteArrayContent(new byte[1024 * 1024 + 1]);
        using var response = await client.PostAsync("/mcp", body, Cancellation);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, provider.Reads);
    }
}

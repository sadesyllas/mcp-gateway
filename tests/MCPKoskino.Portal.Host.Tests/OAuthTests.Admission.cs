using MCPKoskino.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task AdmissionReservesDirectCapacityAndReleasesCancelledWorkAcrossPortals()
    {
        var gate = one.Services.GetRequiredService<Admission>();
        var definition = one.Services.GetRequiredService<PortalConfiguration>().Portals[Host];
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new List<Task>();
        async Task RequestSlot(string id, bool reference, bool accepted)
        {
            var http = new DefaultHttpContext();
            http.Features.Set(definition with { Id = id });
            http.Request.Path = "/mcp";
            if (reference)
                http.Request.Headers.Authorization = "Bearer " + new string('A', 43);
            var pending = gate.AdmitAsync(http, _ => release.Task);
            if (accepted)
            {
                Assert.False(pending.IsCompleted);
                blocked.Add(pending);
                return;
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(1), Ct);
            Assert.Equal(429, http.Response.StatusCode);
            Assert.Equal("1", http.Response.Headers.RetryAfter.ToString());
        }

        for (var i = 0; i < 32; i++)
        {
            await RequestSlot("a", true, true);
            await RequestSlot("b", true, true);
        }
        await RequestSlot("c", true, false);
        for (var i = 0; i < 32; i++)
            await RequestSlot("a", false, true);
        await RequestSlot("a", false, false);
        for (var i = 0; i < 32; i++)
            await RequestSlot("b", false, true);
        await RequestSlot("c", false, false);

        release.SetCanceled(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(blocked));
        release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RequestSlot("a", true, true);
        release.SetResult();
        await blocked.Last();
    }

    [Fact]
    public async Task AdmissionCountsCompletedStartsByVerifiedIdentity()
    {
        var gate = one.Services.GetRequiredService<Admission>();
        var http = new DefaultHttpContext();
        http.Features.Set(one.Services.GetRequiredService<PortalConfiguration>().Portals[Host]);
        http.Features.Set(grantCaller);
        var starts = 0;
        for (var i = 0; i < 201; i++)
            await gate.AuthorizedAsync(http, _ =>
            {
                starts++;
                return Task.CompletedTask;
            });
        Assert.Equal(200, starts);
        Assert.Equal(429, http.Response.StatusCode);
        Assert.Equal("1", http.Response.Headers.RetryAfter.ToString());
    }
}

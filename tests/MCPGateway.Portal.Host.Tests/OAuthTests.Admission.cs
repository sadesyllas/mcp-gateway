using MCPGateway.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task AdmissionSeparatesWizardRoutesAcrossPortalsAndReleasesCancelledReservations()
    {
        BackendGraph();
        await using var app = await StartAsync(graph, provider);
        var gate = app.Services.GetRequiredService<Admission>();
        var definition = app.Services.GetRequiredService<PortalConfiguration>().Portals[Host];
        string[] decisions = [BackendForm, "/signin-backend/search", "/connections/complete/handle", BackendForm];
        string[] management = ["/connections", "/signin-entra/cloudflare-mcp", "/finish", "/entra/resume"];
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new List<Task>();

        DefaultHttpContext Context(string portal, string path)
        {
            var http = new DefaultHttpContext();
            http.Request.Path = path;
            http.Features.Set(definition with { Id = portal });
            return http;
        }

        async Task Refused(string portal, string path)
        {
            var http = Context(portal, path);
            await gate.AdmitAsync(http, _ => throw new InvalidOperationException());
            Assert.Equal(429, http.Response.StatusCode);
            Assert.Equal("1", http.Response.Headers.RetryAfter.ToString());
        }

        foreach (var group in new[] { decisions, management })
        {
            foreach (var portal in new[] { "east", "west" })
            {
                foreach (var path in group)
                {
                    var pending = gate.AdmitAsync(Context(portal, path), _ => release.Task);
                    Assert.False(pending.IsCompleted);
                    held.Add(pending);
                }
                foreach (var path in group.Distinct())
                    await Refused(portal, path);
            }
            await Refused("other", group[0]);
        }
        foreach (var path in new[] { "/authorize", "/token", "/revoke" })
        {
            await Refused("east", path);
            await Refused("other", path);
        }

        // Portals with no managed mappings can use the remaining 16 interactive
        // slots on this replica, with the original D050 per-portal ceiling.
        for (var i = 0; i <= 16; i++)
        {
            var http = Context("unmanaged", "/authorize");
            http.Features.Set(definition with { Id = "unmanaged", Backends = [] });
            var pending = gate.AdmitAsync(http, _ => release.Task);
            if (i < 16)
            {
                Assert.False(pending.IsCompleted);
                held.Add(pending);
            }
            else
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(1), Ct);
                Assert.Equal(429, http.Response.StatusCode);
            }
        }
        // Combined interactive and reference capacity across both kinds of
        // portal. Twenty stalled references still leave four here, twelve total.
        async Task Reference(string id, bool admitted)
        {
            var http = Context(id, "/mcp");
            http.Request.Headers.Authorization = "Bearer " + new string('A', 43);
            var pending = gate.AdmitAsync(http, _ => release.Task);
            if (admitted)
            {
                Assert.False(pending.IsCompleted);
                held.Add(pending);
            }
            else
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(1), Ct);
                Assert.Equal(429, http.Response.StatusCode);
            }
        }
        for (var i = 0; i < 24; i++)
            await Reference("east", true);
        await Reference("east", false);
        for (var i = 0; i < 8; i++)
            await Reference("west", true);
        await Reference("other", false);
        release.SetCanceled(Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(held));
        foreach (var path in decisions.Concat(management).Distinct())
        {
            var http = Context("east", path);
            await gate.AdmitAsync(http, _ => Task.CompletedTask);
            Assert.Equal(200, http.Response.StatusCode);
        }
    }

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

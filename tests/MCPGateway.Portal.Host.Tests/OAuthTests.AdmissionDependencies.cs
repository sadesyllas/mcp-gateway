using System.Net;
using MCPGateway.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private sealed class Barrier(int count)
    {
        private int entered;
        private readonly TaskCompletionSource full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task EnterAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref entered) == count)
                full.TrySetResult();
            return resume.Task.WaitAsync(ct);
        }

        internal Task FullAsync() => full.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        internal void Release() => resume.TrySetResult();
    }

    private sealed class WaitingConfiguration(OpenIdConnectConfiguration configuration, Barrier wait)
        : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
        {
            await wait.EnterAsync(cancel);
            return configuration;
        }

        public void RequestRefresh() { }
    }

    [Fact]
    public async Task AdmissionReservesReferenceCapacityWhileBothMetadataSourcesStall()
    {
        var reference = await Redeem(first, await Code());
        var tokens = new List<string>();
        for (var i = 0; i < 32; i++)
        {
            provider.UserId = Guid.NewGuid().ToString();
            tokens.Add(await WorkloadAsync());
        }
        var document = new Barrier(16);
        var entra = new Barrier(32);
        var path = QueryHelpers.AddQueryString("/authorize", Request(Document));
        provider.BeforeMetadata = document.EnterAsync;
        var logins = Enumerable.Range(0, 16).Select(_ => first.GetAsync(path, Ct)).ToArray();
        Task[] direct;
        try
        {
            await document.FullAsync();
            using var refused = await first.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
            await List(first, tokens[0], HttpStatusCode.OK);
            await List(first, reference, HttpStatusCode.OK);

            var jwt = one.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("DirectEntra:cloudflare-mcp");
            jwt.ConfigurationManager = new WaitingConfiguration(provider.Configuration(), entra);
            direct = tokens.Select(token => List(first, token, HttpStatusCode.OK)).ToArray();
            await entra.FullAsync();
            await WireBackend.SendAsync(first, tokens[0], expected: HttpStatusCode.TooManyRequests);
            await WireBackend.SendAsync(first, "seeded-malformed", expected: HttpStatusCode.TooManyRequests);
            await WireBackend.SendAsync(first, reference, change: request =>
            {
                request.Headers.Remove("Authorization");
                request.Headers.Add("Authorization", "bEaReR   " + reference);
            });
            await List(first, reference, HttpStatusCode.OK);
            await List(first, new string('A', 43), HttpStatusCode.Unauthorized);
            Assert.Equal("MCPGateway ready", await first.GetStringAsync("/health/ready", Ct));
        }
        finally
        {
            document.Release();
            entra.Release();
        }
        await Task.WhenAll(direct);
        foreach (var login in await Task.WhenAll(logins))
        {
            using (login)
                Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        }
        using var fresh = await first.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.Redirect, fresh.StatusCode);
        await List(first, tokens[0], HttpStatusCode.OK);
        await List(first, reference, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/authorize", 8)]
    [InlineData(BackendForm, 4)]
    public async Task AdmissionRefusalsProtectCallbacksBeforeReadingOrConsumingState(string blockedPath, int count)
    {
        BackendGraph();
        await using var portal = await StartAsync(graph, provider);
        using var client = Http(portal);
        using var oauth = new IndependentProvider();
        oauth.Attach(portal);
        var callback = await Connect(client, client, oauth);
        var gate = portal.Services.GetRequiredService<Admission>();
        var definition = portal.Services.GetRequiredService<PortalConfiguration>().Portals[Host];
        DefaultHttpContext Context(string path)
        {
            var http = new DefaultHttpContext();
            http.Features.Set(definition);
            http.Request.Path = path;
            return http;
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockers = Enumerable.Range(0, count).Select(_ => gate.AdmitAsync(Context(blockedPath), _ => release.Task)).ToArray();
        try
        {
            using var refused = await Send(client, callback.Path, callback.Cookies);
            await Verify(refused, HttpStatusCode.TooManyRequests);
            Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
            using var body = new ByteArrayContent(new byte[Admission.BodyLimit + 1]);
            using var oversized = await client.PostAsync(callback.Path, body, Ct);
            await Verify(oversized, HttpStatusCode.RequestEntityTooLarge);
            Assert.Equal(0, oauth.Exchanges);
        }
        finally
        {
            release.SetResult();
            await Task.WhenAll(blockers);
        }
        using var accepted = await Send(client, callback.Path, callback.Cookies);
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal(1, oauth.Exchanges);

        await portal.StopAsync(Ct);
        var context = Context("/signin-entra/cloudflare-mcp");
        context.Request.QueryString = new("?code=seeded-code&state=seeded-state");
        await gate.AdmitAsync(context, _ => throw new InvalidOperationException());
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-referrer", context.Response.Headers["Referrer-Policy"].ToString());
        Assert.DoesNotContain("seeded-", string.Join("", context.Response.Headers));

        static async Task Verify(HttpResponseMessage response, HttpStatusCode status)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
            Assert.Contains("default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
            Assert.DoesNotContain("seeded-", response.Headers.ToString());
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        }
    }
}

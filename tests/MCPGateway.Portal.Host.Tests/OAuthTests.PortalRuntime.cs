using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task PortalArtLoadsLocalRuntimeAndFinishesAcrossSharedReturn()
    {
        SharedLogin();
        await using var left = await StartAsync(graph, provider);
        using var a = Http(left);
        if (Environment.GetEnvironmentVariable("MCPGATEWAY_TEST_PORTAL_IMAGE") is not { Length: > 0 } image)
        {
            await using var right = await StartAsync(graph, provider);
            using var b = Http(right);
            await CheckRuntimeAsync(a, b);
            return;
        }

        // Opt-in packaged smoke test. Both the Linux runner and the stock
        // portal use the same Docker host's loopback PostgreSQL port.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var origin = new Uri($"https://127.0.0.1:{port}");
        await using var container = new ContainerBuilder(image)
            .WithImagePullPolicy(PullPolicy.Never)
            .WithCreateParameterModifier(c => c.HostConfig!.NetworkMode = "host")
            .WithResourceMapping(DirectoryPath.Of(graph.Root), DirectoryPath.Of("/fixture/"))
            .WithEnvironment("ConfigDirectory", "/fixture")
            .WithEnvironment("SecretDirectory", "/fixture/secrets")
            .WithEnvironment("ASPNETCORE_URLS", origin.GetLeftPart(UriPartial.Authority))
            .WithEnvironment("Kestrel__Certificates__Default__Path", "/fixture/secrets/oauth_signing.pfx")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(port, o => o.WithTimeout(TimeSpan.FromSeconds(30))))
            .Build();
        await container.StartAsync(Ct);
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(graph.Secrets, "oauth_signing.pfx"), null);
        using var packaged = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer?.Thumbprint == cert.Thumbprint
        })
        { BaseAddress = origin };
        await CheckRuntimeAsync(a, packaged);
    }

    private async Task CheckRuntimeAsync(HttpClient fixture, HttpClient peer)
    {
        await using var ingress = await AlternatingIngress(fixture, peer, splitAtResume: true);
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        page.SetDefaultTimeout(10000);
        var assets = new ConcurrentBag<IRequest>();
        var diagnostics = new ConcurrentBag<string>();
        page.Request += (_, request) => { if (!request.IsNavigationRequest) assets.Add(request); };
        page.Console += (_, message) => diagnostics.Add(message.Text);
        page.PageError += (_, error) => diagnostics.Add(error);
        await OpenReview(page);
        Assert.StartsWith(Origin + "entra/resume?handoff=", page.Url);
        var exported = typeof(Program).Assembly.GetManifestResourceInfo("Assets/harbor.riv") != null;
        Assert.Equal(exported ? 1 : 0, await page.Locator("script[src='/art/scene.js']").CountAsync());
        if (!exported)
        {
            // Validate packaged JS and WASM independently while export is pending.
            await page.AddScriptTagAsync(new() { Url = "/art/rive.js" });
            Assert.True(await page.EvaluateAsync<bool>("""
                async () => {
                    const loader = rive.RuntimeLoader;
                    loader.setWasmUrl("/art/rive.wasm");
                    loader.setWasmFallbackUrl(null);
                    loader.setWasmThreadsUrl(null);
                    loader.setWasmBinary(await (await fetch("/art/rive.wasm")).arrayBuffer());
                    return typeof (await loader.awaitInstance()).load === "function";
                }
                """));
        }
        else
        {
            var canvas = page.Locator("canvas");
            await canvas.WaitForAsync();
            var frame = await canvas.EvaluateAsync<string>("el => el.toDataURL()");
            await page.WaitForFunctionAsync("frame => document.querySelector('canvas').toDataURL() !== frame", frame);
            await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
            await canvas.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        }
        await page.Locator("button[value=finish]").ClickAsync();
        await page.WaitForURLAsync(WebRedirect + "?*");
        var code = QueryHelpers.ParseQuery(new Uri(page.Url).Query)["code"].ToString();
        var reference = await Redeem(fixture, code, Client, WebRedirect);
        await page.GotoAsync(Origin + "connections");
        await page.Locator("button[name=logout]").ClickAsync();
        Assert.Contains("Signed out", await page.InnerTextAsync("main"));
        await List(fixture, reference, HttpStatusCode.Unauthorized);
        foreach (var file in new[] { "portal.css", "voyage.svg", "rive.js", "rive.wasm" })
            Assert.Contains(assets, asset => asset.Url == Origin + "art/" + file);
        foreach (var asset in assets)
        {
            Assert.StartsWith(Origin + "art/", asset.Url);
            Assert.Empty(new Uri(asset.Url).Query);
            Assert.True(await asset.HeaderValueAsync("referer") is null or "https://" + Host + "/");
        }
        Assert.DoesNotContain(diagnostics, text => text.Contains("seeded-") || text.Contains("handoff=") ||
            text.Contains("Content Security Policy") || text.Contains(code) || text.Contains(reference));
    }
}

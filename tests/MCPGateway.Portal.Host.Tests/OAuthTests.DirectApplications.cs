using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const string OtherApplication = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    private void LabelApplication(string label) => graph.Edit("portals/cloudflare-mcp", p =>
        p["directApplications"] = new JsonObject
        {
            [Proxy] = new JsonObject { ["displayName"] = label },
            [OtherApplication] = new JsonObject { ["displayName"] = label }
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectApplicationBrowserShowsBothIdsAsTextAndRequiresSeparateConsent(bool assets)
    {
        BackendGraph();
        var label = "<img src=untrusted> " + new string('A', 180);
        LabelApplication(label);
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new()
        {
            IgnoreHTTPSErrors = true,
            JavaScriptEnabled = assets,
            HasTouch = true,
            ReducedMotion = assets ? ReducedMotion.NoPreference : ReducedMotion.Reduce,
            ViewportSize = new() { Width = 390, Height = 844 }
        });
        page.SetDefaultTimeout(10000);
        if (!assets)
            await page.RouteAsync("**/art/*", route => route.AbortAsync());
        foreach (var (method, app) in new[] { ("initialize", Proxy), ("server/discover", OtherApplication), ("tools/list", Api) })
        {
            using var response = await Protocol(a, provider.DirectToken(app), method, method == "initialize");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await page.GotoAsync(Origin + "connections");
        Assert.Equal(3, await page.GetByRole(AriaRole.Radio).CountAsync());
        Assert.DoesNotContain("independent", await page.InnerTextAsync("main"));
        Assert.Equal(0, await page.Locator("main img").CountAsync());
        foreach (var id in new[] { Proxy, OtherApplication, Api })
        {
            var item = page.Locator("label").Filter(new() { HasText = id });
            Assert.Equal(id == Api ? id : label + "\n" + id, (await item.InnerTextAsync()).Trim());
        }
        var radio = page.GetByRole(AriaRole.Radio, new() { Name = Proxy });
        if (assets)
        {
            await Feedback(page.Locator("label").Filter(new() { HasText = Proxy }), "boxShadow", () => radio.TapAsync());
            await page.EvaluateAsync("document.body.style.zoom='150%'");
            Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        }
        else
            await radio.PressAsync("Space");
        Assert.True(await radio.IsCheckedAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "Review access" }).PressAsync("Enter");
        await page.Locator(".flow").WaitForAsync();
        Assert.Contains(label, await page.InnerTextAsync(".flow"));
        Assert.Contains(Proxy, await page.InnerTextAsync(".flow"));
        Assert.DoesNotContain(OtherApplication, await page.InnerTextAsync("main"));
        Assert.Null(await SearchGrant(left, null).ReadAsync(Ct));
        await ChooseConnectionAction(page, "skip");
        Assert.Contains("Review complete", await page.InnerTextAsync("main"));
        Assert.Null(await SearchGrant(right, null).ReadAsync(Ct));
        await page.GotoAsync(Origin + "connections");
        Assert.Equal(2, await page.GetByRole(AriaRole.Radio).CountAsync());
        Assert.False(await radio.IsVisibleAsync());
    }
}

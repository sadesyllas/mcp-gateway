using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using MCPGateway.Observability;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    // Capture only synthetic browser content. No browser chrome, network dump,
    // serialized documents, cookies or form values are exported.
    private static async Task Screen(IPage page, string state, string expected)
    {
        await page.WaitForLoadStateAsync();
        var body = await page.InnerTextAsync("main");
        Assert.Contains(expected, body);
        Assert.DoesNotContain("seeded-", body);
        Assert.Single(await page.Locator("h1").AllAsync());
        foreach (var width in new[] { 1280, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, 844);
            Assert.True(await page.EvaluateAsync<bool>("""
                () => document.documentElement.scrollWidth <= innerWidth &&
                [...document.querySelectorAll('button:not(details:not([open]) button,dialog:not([open]) button),label,summary')].every(el =>
                    el.offsetHeight >= 44 && el.innerText.trim() && el.scrollWidth <= el.clientWidth + 1)
                """), state + " at " + width);
            if (width != 320 && Environment.GetEnvironmentVariable("MCPGATEWAY_CAPTURES") is { } folder)
            {
                // Capture at document height. Tiled captures on some Chromium
                // builds can repeat the first viewport below the fold.
                var height = await page.EvaluateAsync<int>("""
                    () => document.querySelector("dialog[open]") ?
                        Math.max(844, Math.ceil(document.querySelector("dialog[open]").scrollHeight / .92)) :
                        document.documentElement.scrollHeight
                    """);
                await page.SetViewportSizeAsync(width, height);
                await page.ScreenshotAsync(new() { Animations = ScreenshotAnimations.Disabled, Path = Path.Combine(folder, $"{state}-{width}.png") });
            }
        }
        await page.SetViewportSizeAsync(1280, 844);
    }

    private static async Task<IResponse> OpenReview(IPage page)
    {
        var parameters = Request();
        parameters["redirect_uri"] = WebRedirect;
        var response = await page.GotoAsync(QueryHelpers.AddQueryString(Origin + "authorize", parameters));
        await page.Locator("main").WaitForAsync();
        return response!;
    }

    private static async Task CheckApprovedChoices(IPage page)
    {
        foreach (var label in new[] { "Keep access", "Revoke access", "Cancel" })
            Assert.True(await page.GetByRole(AriaRole.Button, new() { Name = label, Exact = true }).IsVisibleAsync());
        Assert.Equal("Manage connection", await page.InnerTextAsync("details.manage summary"));
        Assert.Equal("revoke-effect", await page.Locator("button[value=withdraw]").GetAttributeAsync("aria-describedby"));
        var scope = await page.InnerTextAsync("#revoke-effect");
        Assert.Contains("across all its sessions on this portal", scope);
        Assert.Contains("Other clients keep access", scope);
        Assert.Equal("Allow and replace", await page.Locator("details button[value=connect]").TextContentAsync());
        Assert.Equal("Remove portal access", await page.Locator("details button[value=remove-portal]").TextContentAsync());
        Assert.Equal("Disconnect everywhere", await page.Locator("details button[value=disconnect]").TextContentAsync());
    }

    private static ILocator DashboardCard(IPage page, string key) =>
        page.Locator("section.connection").Filter(new() { Has = page.Locator(".record").GetByText(key, new() { Exact = true }) });

    private static async Task ReopenConnections(IPage page)
    {
        var link = page.GetByRole(AriaRole.Link, new() { Name = "reopen Connections" });
        Assert.Equal("/connections", await link.GetAttributeAsync("href"));
        var visit = await page.RunAndWaitForRequestAsync(() => link.PressAsync("Enter"), Origin + "connections");
        Assert.Equal("GET", visit.Method);
        await page.GetByRole(AriaRole.Radio, new() { Name = Proxy }).WaitForAsync();
        Assert.Equal(1, await page.GetByRole(AriaRole.Radio).CountAsync());
    }

    private static async Task<ILocator> ConfirmDisconnect(IPage page, string key)
    {
        var card = DashboardCard(page, key);
        await card.Locator("summary").ClickAsync();
        return await ConfirmRemoval(page, card, key, global: true);
    }

    private static async Task<ILocator> ConfirmRemoval(IPage page, ILocator container, string key, bool global)
    {
        var label = global ? "Disconnect everywhere" : "Remove portal access";
        var open = container.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
        await open.ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = label + "? " + key, Exact = true });
        Assert.True(await dialog.IsVisibleAsync());
        Assert.True(await dialog.Locator("h2").EvaluateAsync<bool>("el => el.matches(':focus')"));
        Assert.Equal(2, await dialog.GetByRole(AriaRole.Button).CountAsync());
        return dialog.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
    }

    private static async Task ReviewBothScopes(IPage page, string key, string local, string global)
    {
        foreach (var all in new[] { false, true })
        {
            await ConfirmRemoval(page, page.Locator("details.manage"), key, all);
            await Screen(page, all ? global : local, all ? "Disconnect everywhere?" : "Remove portal access?");
            await page.GetByRole(AriaRole.Dialog).GetByText("Cancel", new() { Exact = true }).ClickAsync();
            Assert.False(await page.GetByRole(AriaRole.Dialog).IsVisibleAsync());
        }
    }

    private static async Task DashboardResult(IPage page, string state, string name, string outcome, bool retained = false)
    {
        await Screen(page, state, outcome);
        Assert.Equal("Your connections", await page.InnerTextAsync("h1"));
        var notice = page.GetByRole(AriaRole.Status, new() { Name = name + " · Access updated", Exact = true });
        Assert.True(await notice.IsVisibleAsync());
        var confirmation = await notice.InnerTextAsync();
        Assert.Contains(outcome, confirmation);
        Assert.Contains(retained ? "on this portal" : "on every portal", confirmation);
        Assert.Contains("oauth:cli", confirmation);
        Assert.Contains(Host, confirmation);
        var card = DashboardCard(page, name);
        Assert.Equal(retained ? "Connected." : "Disconnected.", await card.Locator(".badge").InnerTextAsync());
        Assert.True(await card.GetByLabel("Manage " + name).IsVisibleAsync());
        Assert.Equal(retained ? 2 : 0, await card.Locator("dialog").CountAsync());
        Assert.False(await card.Locator("button[value=disconnect]").IsVisibleAsync());
        Assert.Equal(0, await card.Locator(".impact").CountAsync());
    }

    // Sample the computed pixels' inputs during a real interaction, then
    // require a return to the resting state without moving focus away.
    private static async Task Feedback(ILocator target, string property, Func<Task> interact)
    {
        Task<string> Value() => target.EvaluateAsync<string>("(el, key) => getComputedStyle(el)[key]", property);
        var before = await Value();
        await interact();
        var during = await target.EvaluateAsync<string>("""
            async (el, key) => {
                await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                return getComputedStyle(el)[key];
            }
            """, property);
        Assert.NotEqual(before, during);
        await target.Page.WaitForFunctionAsync("() => document.getAnimations().length === 0", null, new() { Timeout = 2000 });
        Assert.Equal(before, await Value());
    }

    [Fact]
    public async Task PortalArtSeparatesSessionsFromTwoConnectionsToTheSameBackend()
    {
        CloudflareGraph(true);
        LabelApplication("Engineering desktop");
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = JsonNode.Parse("""
            ["cloudflare", {"backend":"cloudflare","connection":"work","prefix":"office","allow":["docs"]}]
            """));
        using var oauth = new IndependentProvider { Cloudflare = true, Offline = true };
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "docs") };
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        foreach (var app in new[] { left, right })
        {
            oauth.Attach(app);
            target.Attach(app, "cloudflare");
        }
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        page.SetDefaultTimeout(10000);
        var assets = new ConcurrentBag<IRequest>();
        var diagnostics = new ConcurrentBag<string>();
        page.Console += (_, message) => diagnostics.Add(message.Text);
        page.PageError += (_, error) => diagnostics.Add(error);
        page.Request += (_, request) => { if (!request.IsNavigationRequest) assets.Add(request); };
        await page.RouteAsync(IndependentProvider.CloudflareIssuer + "/authorize?*", route =>
        {
            var url = oauth.Accept(new Uri(route.Request.Url));
            return route.FulfillAsync(new() { Status = 302, Headers = new Dictionary<string, string> { ["Location"] = url } });
        });
        await OpenReview(page);
        await Screen(page, "01-connect", "cloudflare/default");
        Assert.Equal(0, await page.Locator("details").CountAsync());
        var pulse = page.Locator(".pulse");
        Assert.Empty(await page.EvaluateAsync<string[]>("document.getAnimations().map(a => a.animationName)"));
        await Feedback(pulse, "strokeDashoffset", () => page.Keyboard.PressAsync("Tab"));
        Assert.True(await page.Locator("button[value=connect]").EvaluateAsync<bool>(
            "el => el.matches(':focus-visible') && parseInt(getComputedStyle(el).outlineWidth) >= 3"));
        await page.Keyboard.PressAsync("Enter");
        await page.GetByText("Connection work").WaitForAsync();
        await Screen(page, "02-work", "office__");
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        await page.Locator("button[value=connect]").HoverAsync();
        Assert.Equal(0, await page.EvaluateAsync<int>("document.getAnimations().length"));
        await page.Mouse.MoveAsync(0, 0);
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.NoPreference });
        await Feedback(pulse, "strokeDashoffset", () => page.Locator("button[value=connect]").HoverAsync());
        await page.Locator("button[value=skip]").HoverAsync();
        Assert.Equal("none", await pulse.EvaluateAsync<string>("el => getComputedStyle(el).animationName"));
        await page.Locator("button[value=connect]").ClickAsync();
        await Screen(page, "03-summary", "cloudflare/work");
        Assert.Equal([Client, Host, "cloudflare/default", "cloudflare/work"],
            await page.Locator(".route bdi").AllTextContentsAsync());
        Assert.Contains("must redeem", await page.InnerTextAsync("main"));
        Assert.Equal(3, await pulse.CountAsync());
        var finish = page.Locator("button[value=finish]");
        await Feedback(pulse.First, "strokeDashoffset", () => finish.HoverAsync());
        await page.Mouse.MoveAsync(0, 0);
        await page.SetViewportSizeAsync(320, 844);
        await page.EvaluateAsync("document.documentElement.style.fontSize = '200%'");
        Assert.True(await page.Locator(".route").EvaluateAsync<bool>("""
            el => el.scrollWidth <= el.clientWidth + 1 && el.getBoundingClientRect().right <= innerWidth &&
                [...el.querySelectorAll('.node')].every(node => node.scrollWidth <= node.clientWidth + 1)
            """));
        await page.EvaluateAsync("document.documentElement.style.fontSize = ''");
        await page.SetViewportSizeAsync(390, 844);
        await page.Keyboard.PressAsync("Tab");
        await page.Keyboard.PressAsync("Tab");
        Assert.True(await finish.EvaluateAsync<bool>("el => el.matches(':focus-visible')"));
        await page.WaitForFunctionAsync("""
            () => [...document.querySelectorAll('.route li .pulse')].every(el =>
                parseFloat(getComputedStyle(el).strokeDashoffset) < 0)
            """);
        await page.Keyboard.PressAsync("Tab");
        Assert.Empty(await page.Locator(".route").EvaluateAsync<string[]>(
            "el => el.getAnimations({subtree:true}).map(a => a.animationName)"));
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        await finish.HoverAsync();
        Assert.Equal(0, await page.EvaluateAsync<int>("document.getAnimations().length"));
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.NoPreference });
        await page.Locator("button[value=finish]").ClickAsync();
        await page.WaitForURLAsync(WebRedirect + "?*");
        var code = QueryHelpers.ParseQuery(new Uri(page.Url).Query)["code"].ToString();
        await page.GotoAsync(Origin + "connections");
        await Screen(page, "04-awaiting", "Waiting for cli to finish signing in");
        var session = page.Locator(".session button");
        Assert.Equal("Cancel sign-in", await session.InnerTextAsync());
        Assert.Contains("all your pending requests on this portal", await page.InnerTextAsync("#session-effect"));
        var details = page.Locator("details").First;
        var disclosure = details.Locator("summary");
        Assert.False(await details.Locator("dl").IsVisibleAsync());
        await Feedback(disclosure, "boxShadow", () => disclosure.FocusAsync());
        await page.Keyboard.PressAsync("Enter");
        Assert.True(await details.Locator("dl").IsVisibleAsync());
        var fields = await details.InnerTextAsync();
        foreach (var field in new[] { "https://mcp.cloudflare.com/mcp", "Sign-in issuer", "Requested scopes", "Granted scopes", "Connected since" })
            Assert.Contains(field, fields);
        await page.Keyboard.PressAsync("Space");
        Assert.False(await details.Locator("dl").IsVisibleAsync());
        var reference = await Redeem(b, code, Client, WebRedirect);
        var direct = provider.AccessToken!;
        Assert.Empty((await WireBackend.SendAsync(a, direct))["result"]!["tools"]!.AsArray());
        await ReopenConnections(page);
        await Screen(page, "05-applications", "Applications requesting access");
        Assert.Contains("Engineering desktop", await page.InnerTextAsync("label"));
        Assert.Equal("Sign out", await session.InnerTextAsync());
        Assert.DoesNotContain("Waiting for", await page.InnerTextAsync(".session"));
        Assert.Equal(2, await page.Locator("section.connection").CountAsync());
        foreach (var (name, prefix) in new[] { ("default", "cf"), ("work", "office") })
        {
            var card = DashboardCard(page, "cloudflare/" + name);
            Assert.Contains("Cloudflare · " + name, await card.InnerTextAsync());
            Assert.Contains("Approved clients on this portal 1", await card.InnerTextAsync());
            await card.Locator(".inspect summary").ClickAsync();
            var text = await card.InnerTextAsync();
            Assert.Contains($"Tool prefix {prefix}__", text);
            Assert.Contains("Unknown", text);
            Assert.Contains("Client approvals 1", text);
            Assert.Contains("oauth:cli", text);
            Assert.Contains("Remove portal access", text);
            Assert.Contains("Disconnect", text);
            Assert.DoesNotContain("Sign out", text);
        }
        async Task Select()
        {
            await page.GetByRole(AriaRole.Radio, new() { Name = Proxy }).CheckAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Review access" }).ClickAsync();
        }
        Task<string[]> VisibleActions(ILocator container) => container.GetByRole(AriaRole.Button)
            .EvaluateAllAsync<string[]>("buttons => buttons.map(button => button.value || button.innerText)");
        await Select();
        await Screen(page, "06-approve", "saved");
        Assert.Contains("Engineering desktop", await page.InnerTextAsync(".flow"));
        Assert.Contains(Proxy, await page.InnerTextAsync(".flow"));
        var management = page.Locator("details");
        var manage = management.Locator("summary");
        Assert.Equal("Manage connection", await manage.InnerTextAsync());
        Assert.Equal(["approve", "skip", "cancel"], await VisibleActions(page.Locator("main")));
        Assert.False(await management.Locator(":scope > .impact").IsVisibleAsync());
        await Feedback(manage, "boxShadow", () => manage.FocusAsync());
        await page.Keyboard.PressAsync("Enter");
        Assert.Contains("Approved · oauth:cli", await management.InnerTextAsync());
        Assert.Equal(["connect", "Remove portal access", "Disconnect everywhere"], await VisibleActions(management));
        await ReviewBothScopes(page, "cloudflare/default", "06b-portal", "06c-global");
        await manage.PressAsync("Space");
        await page.Keyboard.PressAsync("Tab");
        Assert.True(await page.Locator("button[value=cancel]").EvaluateAsync<bool>("el => el.matches(':focus-visible')"));
        await page.Locator("button[value=approve]").ClickAsync();
        await page.Locator("button[value=skip]").ClickAsync();
        await Screen(page, "07-direct", "List tools again");
        Assert.Equal(2, (await WireBackend.SendAsync(b, direct))["result"]!["tools"]!.AsArray().Count);
        await page.GotoAsync(Origin + "connections");
        await Screen(page, "08-distinct", "Approved clients on this portal 2");
        var overview = await page.EvaluateAsync<double>("performance.timeOrigin");
        var home = DashboardCard(page, "cloudflare/default");
        var work = DashboardCard(page, "cloudflare/work");
        Assert.Contains("Approved clients on this portal 2", await home.InnerTextAsync());
        Assert.Contains("Approved clients on this portal 1", await work.InnerTextAsync());
        Assert.Equal(0, await page.Locator(".card-controls details[open]").CountAsync());
        await home.Locator(".inspect summary").PressAsync("Enter");
        await Screen(page, "08b-details", "Client approvals 2");
        var remove = home.GetByRole(AriaRole.Button, new() { Name = "Remove portal access" });
        await remove.PressAsync("Enter");
        var dialog = page.GetByRole(AriaRole.Dialog);
        Assert.True(await dialog.Locator("h2").EvaluateAsync<bool>(
            "el => el.matches(':focus') && parseInt(getComputedStyle(el).outlineWidth) >= 3"));
        await Screen(page, "08d-portal", "Access on this portal");
        Assert.Contains("Client approvals 2", await dialog.InnerTextAsync());
        Assert.Contains(Proxy, await dialog.InnerTextAsync());
        await page.Keyboard.PressAsync("Escape");
        Assert.True(await remove.EvaluateAsync<bool>("el => el.matches(':focus')"));
        await work.Locator("summary").PressAsync("Enter");
        var detach = work.GetByRole(AriaRole.Button, new() { Name = "Disconnect everywhere" });
        await detach.PressAsync("Enter");
        var confirmation = await dialog.InnerTextAsync();
        Assert.Contains("Approved · oauth:cli", confirmation);
        Assert.DoesNotContain("cloudflare/default", confirmation);
        Assert.DoesNotContain(Proxy, confirmation);
        await Screen(page, "08c-confirm", "Disconnect everywhere?");
        await page.Keyboard.PressAsync("Tab");
        Assert.Equal("Cancel", await page.InnerTextAsync(":focus"));
        await page.Keyboard.PressAsync("Space");
        Assert.True(await detach.EvaluateAsync<bool>("el => el.matches(':focus')"));
        Assert.False(await dialog.IsVisibleAsync());
        Assert.True(await home.Locator(".snapshot").IsVisibleAsync());
        Assert.Equal(overview, await page.EvaluateAsync<double>("performance.timeOrigin"));
        await Select();
        await Screen(page, "09-withdraw", "Already approved");
        Assert.Equal(["keep", "withdraw", "cancel"], await VisibleActions(page.Locator("main")));
        await CheckApprovedChoices(page);
        await page.GetByRole(AriaRole.Button, new() { Name = "Revoke access", Exact = true }).ClickAsync();
        Assert.Contains("cloudflare/default — Revoked access for this client.", await page.InnerTextAsync(".summary"));
        await page.Locator("button[value=skip]").ClickAsync();
        Assert.Contains("cloudflare/default — Revoked access for this client.", await page.InnerTextAsync(".summary"));
        Assert.Contains("cloudflare/work — Skipped.", await page.InnerTextAsync(".summary"));
        Assert.Empty((await WireBackend.SendAsync(a, direct))["result"]!["tools"]!.AsArray());
        await page.GotoAsync(Origin + "connections");
        await work.Locator("summary").ClickAsync();
        await Feedback(work.Locator(".danger strong"), "backgroundColor", () => detach.HoverAsync());
        var disconnect = await ConfirmRemoval(page, work, "cloudflare/work", global: true);
        await disconnect.ClickAsync();
        await DashboardResult(page, "10-disconnect", "cloudflare/work", "Provider revocation unavailable");
        await home.Locator(".inspect summary").ClickAsync();
        Assert.Equal("Approved · oauth:cli", await home.Locator(".snapshot .impact li bdi").InnerTextAsync());
        Assert.DoesNotContain("cloudflare/default", await page.InnerTextAsync(".confirmation"));
        Assert.Equal(2, (await WireBackend.SendAsync(b, reference))["result"]!["tools"]!.AsArray().Count);
        await OpenReview(page);
        await page.Locator("button[value=keep]").ClickAsync();
        oauth.Fault = "down";
        await page.Locator("button[value=connect]").ClickAsync();
        await Screen(page, "11-mixed", "Provider unavailable");
        Assert.Equal("Kept access.", await page.Locator(".route li span").InnerTextAsync());
        Assert.Equal("cloudflare/default", await page.Locator(".route li bdi").InnerTextAsync());
        Assert.Contains("cloudflare/work", await page.Locator(".summary").InnerTextAsync());
        await OpenReview(page);
        await page.Locator("button[value=cancel]").ClickAsync();
        await Screen(page, "12-cancel", "Login cancelled");
        await page.GotoAsync(Origin + "connections");
        await page.Locator("button[name=logout]").ClickAsync();
        await Screen(page, "13-signout", "Signed out");
        await List(a, reference, HttpStatusCode.Unauthorized);
        await page.GotoAsync(Origin + "connections");
        await Screen(page, "27-retained", "No active or pending sessions");
        await home.Locator(".inspect summary").ClickAsync();
        await (await ConfirmRemoval(page, home, "cloudflare/default", global: false)).ClickAsync();
        await DashboardResult(page, "28-remove", "cloudflare/default", "Access removed for all clients", retained: true);
        Assert.Contains(assets, asset => asset.Url == Origin + "art/portal.css");
        foreach (var asset in assets)
        {
            Assert.Contains(asset.Url, new[] { Origin + "art/portal.css", Origin + "art/mark.svg" });
            Assert.True(await asset.HeaderValueAsync("referer") is null or "https://" + Host + "/");
        }
        Assert.DoesNotContain(diagnostics, text => text.Contains("seeded-") || text.Contains("handoff=") ||
            text.Contains("state=") || text.Contains("Content Security Policy") || text.Contains(reference));
    }

    [Theory]
    [InlineData("no-script")]
    [InlineData("reduced")]
    [InlineData("missing")]
    [InlineData("touch")]
    public async Task PortalArtPreservesZeroBackendFlow(string mode)
    {
        await using var ingress = await AlternatingIngress(first, second);
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new()
        {
            IgnoreHTTPSErrors = true,
            JavaScriptEnabled = mode != "no-script",
            HasTouch = mode == "touch",
            ReducedMotion = mode == "reduced" ? ReducedMotion.Reduce : ReducedMotion.NoPreference
        });
        page.SetDefaultTimeout(10000);
        if (mode == "missing")
            await page.RouteAsync("**/art/*", route => route.AbortAsync());
        if (mode == "reduced")
        {
            await page.GotoAsync(Origin + "connections");
            await Screen(page, "33-empty", "No active or pending sessions");
        }
        await OpenReview(page);
        if (mode == "reduced")
            await Screen(page, "14-zero", "No backends will be connected");
        Assert.Equal([Client, Host], await page.Locator(".route bdi").AllTextContentsAsync());
        Assert.Equal(0, await page.Locator("script, canvas, video").CountAsync());
        if (mode == "reduced")
        {
            await page.Locator("button[value=finish]").HoverAsync();
            Assert.Equal(0, await page.EvaluateAsync<int>("document.getAnimations().length"));
        }
        await page.GetByRole(AriaRole.Button, new() { Name = "Finish" }).ClickAsync();
        await page.WaitForURLAsync(WebRedirect + "?*");
        var code = QueryHelpers.ParseQuery(new Uri(page.Url).Query)["code"].ToString();
        await Redeem(second, code, Client, WebRedirect);
        if (mode is "reduced" or "touch")
            await List(first, provider.AccessToken!, HttpStatusCode.OK);
        await page.GotoAsync(Origin + "connections");
        if (mode == "reduced")
            await Screen(page, "15-empty", "No backends are connected");
        Assert.Equal(0, await page.GetByRole(AriaRole.Radio).CountAsync());
        Assert.DoesNotContain("Applications requesting access", await page.InnerTextAsync("main"));
        await page.Locator("button[name=logout]").ClickAsync();
        Assert.Contains("Signed out", await page.InnerTextAsync("main"));
        if (mode == "reduced")
        {
            await List(first, provider.AccessToken!, HttpStatusCode.OK);
            await page.GotoAsync(Origin + "connections");
            await Screen(page, "29-direct-empty", "No active or pending sessions");
            Assert.DoesNotContain("Review access", await page.InnerTextAsync("main"));
        }
    }

    [Theory]
    [InlineData("direct", true)]
    [InlineData("direct", false)]
    [InlineData("proxy", true)]
    [InlineData("proxy", false)]
    [InlineData("dashboard", true)]
    [InlineData("dashboard", false)]
    public async Task PortalArtConfirmsOnlyTheDisplayedScope(string flow, bool global)
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        pair.Provider.Revoke = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        await pair.StartAsync(configure: ImpactGraph);
        var direct = SearchGrant(pair.Left, null);
        var west = ImpactWest(pair.Right);
        var token = provider.AccessToken!;
        foreach (var grant in new[] { direct, west })
        {
            Assert.True(await grant.ApproveAsync(pair.Original.Generation, Ct));
            Assert.NotNull(await grant.BeginAsync("pending", "seeded-verifier", Ct));
        }
        foreach (var access in new[] { token, pair.Reference })
            Assert.Single((await WireBackend.SendAsync(pair.A, access))["result"]!["tools"]!.AsArray());
        await using var ingress = await AlternatingIngress(pair.A, pair.B);
        await using var endpoints = await BrowserEndpoints(pair.Provider);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new()
        {
            IgnoreHTTPSErrors = true,
            JavaScriptEnabled = false,
            ReducedMotion = ReducedMotion.Reduce,
            HasTouch = true
        });
        page.SetDefaultTimeout(6000);
        if (flow != "proxy")
            await page.RouteAsync("**/art/*", route => route.AbortAsync());
        if (flow == "proxy")
            await OpenReview(page);
        else
            await page.GotoAsync(Origin + "connections");
        if (flow == "direct")
        {
            await page.GetByRole(AriaRole.Radio, new() { Name = Proxy }).CheckAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Review access" }).ClickAsync();
        }
        var details = page.Locator("details");
        await details.Locator("summary").TapAsync();
        var submissions = new ConcurrentBag<IRequest>();
        page.Request += (_, request) => { if (request.IsNavigationRequest) submissions.Add(request); };
        const string key = "search/default";
        var dialog = page.GetByRole(AriaRole.Dialog);
        await ConfirmRemoval(page, details, key, global);
        var impact = await dialog.InnerTextAsync();
        Assert.Contains("Approved · entra:" + Proxy, impact);
        Assert.Contains("Approved · oauth:cli", impact);
        Assert.Contains("Sign-in pending for entra:" + Proxy, impact);
        Assert.Equal(global, impact.Contains("west.example.org", StringComparison.Ordinal));
        Assert.Equal(global, impact.Contains("Sign-in pending for oauth:cli", StringComparison.Ordinal));
        Assert.Contains(global ? "Client approvals 3" : "Client approvals 2", impact);
        Assert.Contains(global ? "Clients with pending sign-ins 2" : "Clients with pending sign-ins 1", impact);
        Assert.Equal(0, await page.EvaluateAsync<int>("document.getAnimations().length"));
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).TapAsync();
        Assert.True(await details.Locator("button[command=show-modal]:focus").IsVisibleAsync());
        await ConfirmRemoval(page, details, key, global);
        await page.Keyboard.PressAsync("Escape");
        Assert.Empty(submissions);
        Assert.Empty(pair.Provider.Revoked);
        Assert.Equal(2L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.True((await direct.ReadAsync(Ct))!.Approved);
        Assert.True((await west.ReadAsync(Ct))!.Approved);
        var confirm = await ConfirmRemoval(page, details, key, global);
        await confirm.PressAsync("Enter");
        Assert.Equal("POST", Assert.Single(submissions).Method);
        var result = await page.InnerTextAsync("main");
        Assert.Contains(global ? "Provider accepted revocation" : "Access removed for all clients", result);
        Assert.Equal(flow == "dashboard", result.Contains("Your connections", StringComparison.Ordinal));
        Assert.Equal(global ? 1 : 0, pair.Provider.Revoked.Count);
        Assert.Equal(global ? 0L : 1L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.Equal(!global, (await west.InspectAsync(Ct))!.LoginPending);
        if (global)
            Assert.Null(await pair.Grant.ReadAsync(Ct));
        else
        {
            Assert.Equal(pair.Original.Generation, (await pair.Grant.ReadAsync(Ct))!.Generation);
            Assert.True((await west.ReadAsync(Ct))!.Approved);
        }
        foreach (var access in new[] { token, pair.Reference })
            Assert.Empty((await WireBackend.SendAsync(pair.B, access))["result"]!["tools"]!.AsArray());
    }

    [Fact]
    public async Task PortalArtKeepsOnlyTheCompletedResultWhenManagementExpires()
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Revocation = RevokeEndpoint;
        await pair.StartAsync();
        pair.Provider.Revoke = _ =>
        {
            pair.Clock.Advance(601);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };
        await using var ingress = await AlternatingIngress(pair.A, pair.B);
        await using var endpoints = await BrowserEndpoints(pair.Provider);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        await page.GotoAsync(Origin + "connections");
        await (await ConfirmDisconnect(page, "search/default")).ClickAsync();
        await Screen(page, "10b-private", "Provider revocation unavailable");
        Assert.Equal("Access updated", await page.InnerTextAsync("h1"));
        Assert.DoesNotContain("search/default", await page.InnerTextAsync("main"));
        Assert.Equal(0, await page.Locator("form").CountAsync());
        Assert.Single(pair.Provider.Revoked);
    }

    [Fact]
    public async Task PortalArtShowsGrantDeadlinesAndIncompleteRecovery()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        await using var ingress = await AlternatingIngress(pair.A, pair.B);
        await using var endpoints = await BrowserEndpoints(pair.Provider);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        page.SetDefaultTimeout(10000);
        await OpenReview(page);
        var tab = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        pair.Clock.Advance(61);
        await tab.GotoAsync(Origin + "connections");
        await Screen(tab, "16-refresh", "Refreshes on next use");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.StallUntil(release);
        var call = Call(pair.B, pair.Reference);
        await pair.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        try
        {
            await tab.GotoAsync(Origin + "connections");
            await Screen(tab, "17-refreshing", "Temporarily unverifiable");
        }
        finally
        {
            release.SetResult();
            await call;
        }
        await page.Locator("button[value=keep]").ClickAsync();
        await Sql("""UPDATE "Interactions" SET "ExpiresAt" = clock_timestamp() - interval '1 hour'""");
        await page.Locator("button[value=finish]").ClickAsync();
        await Screen(page, "18-stale", "Restart login");
        pair.Clock.Advance(301);
        await tab.GotoAsync(Origin + "connections");
        await Screen(tab, "19-expired", "Expired. Needs sign-in.");
        foreach (var app in new[] { pair.Left, pair.Right })
            app.Services.GetRequiredService<CatalogHealth>().Failed(app.Services.GetRequiredService<PortalConfiguration>().Portals[Host]);
        await tab.GotoAsync(Origin + "connections");
        await Screen(tab, "20-degraded", "Some tools may be missing");
        await Sql("ALTER TABLE backend_auth.named_grants RENAME TO inaccessible");
        try
        {
            await tab.GotoAsync(Origin + "connections");
            await Screen(tab, "34-unavailable", "Temporarily unverifiable. Try again later.");
            Assert.Equal(0, await tab.Locator("section.connection button").CountAsync());
        }
        finally
        {
            await Sql("ALTER TABLE backend_auth.inaccessible RENAME TO named_grants");
        }
    }

    [Fact]
    public async Task PortalArtFirstConnectionShowsPendingSignInsBeforeTheChoice()
    {
        SharedBackends();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend };
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true, HasTouch = true, JavaScriptEnabled = false });
        var firstAttempt = await BackendStart(a, b, oauth);
        var west = ImpactWest(right);
        Assert.NotNull(await west.BeginAsync("west", "seeded-verifier", Ct));
        await OpenReview(page);
        await Screen(page, "21b-first", "A successful sign-in cancels the other");
        var decision = page.Locator(".decision");
        Assert.False(await page.Locator(".manage").EvaluateAsync<bool>("el => el.open"));
        Assert.Contains("Skip leaves them unchanged", await decision.InnerTextAsync());
        foreach (var host in new[] { Host, "west.example.org" })
        {
            var row = decision.Locator(".impact li").Filter(new() { HasText = host });
            Assert.True(await row.IsVisibleAsync());
            Assert.Contains("Sign-in pending for oauth:cli", await row.InnerTextAsync());
        }
        await page.Locator("button[value=skip]").PressAsync("Enter");
        Assert.Contains("Skipped", await page.InnerTextAsync("main"));
        Assert.Equal(2L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.Null(await west.ReadAsync(Ct));
        await OpenReview(page);
        await page.SetViewportSizeAsync(390, 844);
        await page.GetByRole(AriaRole.Button, new() { Name = "Allow and connect" }).TapAsync();
        await page.WaitForURLAsync(Origin + "connections/complete/*");
        Assert.Contains("Connected.", await page.InnerTextAsync("main"));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.logins"));
        Assert.True((await SearchGrant(right).ReadAsync(Ct))!.Approved);
        Assert.False((await west.ReadAsync(Ct))!.Approved);
        using var superseded = await Hop(b, firstAttempt.Callback, firstAttempt.Auth, 400);
        Assert.Equal(1, oauth.Exchanges);
    }

    [Fact]
    public async Task PortalArtIsolatesSharedRecoveryAndDisplaysPendingAndDeclinedSignIns()
    {
        SharedBackends();
        using var oauth = new IndependentProvider { ExpectedCallback = SharedBackend };
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        oauth.Attach(left);
        oauth.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true, HasTouch = true, JavaScriptEnabled = false });
        page.SetDefaultTimeout(10000);
        var pending = await BackendStart(a, b, oauth);
        await page.GotoAsync(Origin + "connections");
        await page.Locator(".inspect summary").TapAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Disconnect everywhere" }).TapAsync();
        await Screen(page, "21-pending", "Sign-in pending for oauth:cli");
        Assert.Contains("No connection is saved yet", await page.GetByRole(AriaRole.Dialog).InnerTextAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).TapAsync();
        using var failure = await Hop(b, pending.Callback.Split("&iss")[0], pending.Auth, 400);
        var html = await failure.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Restart login", html);
        Assert.DoesNotContain(Host, html);
        Assert.DoesNotContain("seeded-", html);
        Assert.DoesNotContain("/art/", html);
        Assert.DoesNotContain("/connections", html);
        Assert.DoesNotContain("<script", html);
        var policy = Assert.Single(failure.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("style-src 'nonce-", policy);
        // Replay only the captured synthetic document and its policy for visual
        // inspection. The real handle has already been consumed once above.
        await page.RouteAsync(SharedBackend, route => route.FulfillAsync(new()
        {
            Body = html,
            Status = 400,
            ContentType = "text/html",
            Headers = new Dictionary<string, string> { ["Content-Security-Policy"] = policy }
        }));
        var callbackAssets = new ConcurrentBag<string>();
        void Observe(object? sender, IRequest request)
        {
            if (!request.IsNavigationRequest)
                callbackAssets.Add(request.Url);
        }
        page.Request += Observe;
        await page.GotoAsync(SharedBackend);
        await Screen(page, "22-shared", "Start again");
        Assert.Equal(0, await page.EvaluateAsync<int>("document.getAnimations().length"));
        page.Request -= Observe;
        Assert.Empty(callbackAssets);
        oauth.Deny = true;
        await OpenReview(page);
        await page.Locator("button[value=connect]").ClickAsync();
        await Screen(page, "23-declined", "Connection declined");
        Assert.Equal(0, await page.Locator(".route li").CountAsync());
        Assert.Equal(0, oauth.Exchanges);
        await Replace(SearchGrant(left));
        var west = ImpactWest(right);
        Assert.True(await west.ApproveAsync((await west.ReadAsync(Ct))!.Generation, Ct));
        Assert.NotNull(await west.BeginAsync("west", "seeded-verifier", Ct));
        await OpenReview(page);
        await page.SetViewportSizeAsync(390, 844);
        await page.GetByText("Manage connection", new() { Exact = true }).TapAsync();
        await page.Mouse.MoveAsync(0, 0);
        await page.WaitForFunctionAsync("() => document.getAnimations().length === 0", null, new() { Timeout = 2000 });
        await Screen(page, "30-shared", "west.example.org");
        await ReviewBothScopes(page, "search/default", "30b-portal", "30c-global");
        await CheckApprovedChoices(page);
        Assert.Contains("Sign-in pending", await page.InnerTextAsync("details"));
        await page.Locator("button[value=connect]").ClickAsync();
        await Screen(page, "31-refused", "Connection declined");
        Assert.Equal(0, await page.Locator(".route li").CountAsync());
        oauth.Deny = false;
        await OpenReview(page);
        await ChooseConnectionAction(page, "replace");
        await Screen(page, "35-replaced", "search/default");
        Assert.Equal("search/default", await page.Locator(".route li bdi").InnerTextAsync());
        Assert.False((await west.ReadAsync(Ct))!.Approved);
    }

    [Fact]
    public async Task PortalArtEncodesReportedProviderLabelsAndKeepsActionsVisible()
    {
        BackendGraph();
        await using var app = await StartAsync(graph, provider, https: true);
        var grant = SearchGrant(app);
        var state = await grant.BeginAsync("browser", "seeded-verifier", Ct);
        var login = await grant.TakeAsync("browser", state!, Ct);
        var label = "<img src=/unexpected onerror=alert(1)>" + new string('W', 150);
        Assert.True(await login!.CommitAsync(new Core.BackendTokens("seeded-same-token", DateTimeOffset.UtcNow.AddMinutes(10)),
            ["issues.read"], label, Ct));
        await using var endpoints = await BrowserEndpoints();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, app, endpoints);
        var page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true, JavaScriptEnabled = false, HasTouch = true });
        await page.GotoAsync(Origin + "connections");
        await page.Locator(".inspect summary").TapAsync();
        await Screen(page, "24-long", label);
        Assert.Equal(0, await page.Locator("img[src='/unexpected']").CountAsync());
        await page.EvaluateAsync("document.documentElement.style.fontSize = '200%'");
        await Screen(page, "25-zoom", label);
        await page.SetViewportSizeAsync(320, 844);
        var detach = page.GetByRole(AriaRole.Button, new() { Name = "Disconnect everywhere" });
        await detach.TapAsync();
        Assert.True(await page.GetByRole(AriaRole.Dialog).IsVisibleAsync());
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
        Assert.True(await page.GetByRole(AriaRole.Dialog).EvaluateAsync<bool>("el => el.scrollWidth <= el.clientWidth + 1"));
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).TapAsync();
        Assert.False(await page.GetByRole(AriaRole.Dialog).IsVisibleAsync());
        await detach.TapAsync();
        await page.Locator("button[value=disconnect]").ClickAsync();
        await DashboardResult(page, "26-revocation", "search/default", "Provider revocation unavailable");
        Assert.DoesNotContain(label, await page.InnerTextAsync("main"));
    }
}

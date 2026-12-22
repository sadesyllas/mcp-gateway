using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const string West = "https://west.example.org/";
    private const string SecondClient = "second-client";
    private const string RevokeEndpoint = "https://login.example.org/revoke";

    private void SharedGraph()
    {
        graph.Edit("defaults", f => f["callbackOrigin"] = Origin.TrimEnd('/'));
        BackendGraph();
        foreach (var id in new[] { "alpha", "middle", "beta" })
        {
            File.Copy(Path.Combine(graph.Root, "backends/search.json"), Path.Combine(graph.Root, $"backends/{id}.json"));
            graph.Edit("backends/" + id, b =>
            {
                b["code"] = id[..1];
                b["auth"]!["registration"] = "preRegistered";
                b["auth"]!["clientId"] = "registered-" + id;
                b["tools"]!["allow"] = new JsonArray(id == "beta" ? "read" : "search");
                if (id == "beta")
                    b["backendSession"]!["maxDuration"] = "8h";
            });
        }
        graph.Edit("portals/cloudflare-mcp", p =>
        {
            var clients = p["clients"]!["registered"]!.AsArray();
            graph.Edit("clients/cli", c => graph.Write("clients/" + SecondClient, c));
            clients.Add(SecondClient);
            p["backends"] = ExampleGraph.Mappings("alpha", "middle", "beta");
            graph.Edit("portals/west", west =>
            {
                west["oauth"] = p["oauth"]!.DeepClone();
                west["clients"] = p["clients"]!.DeepClone();
                graph.Edit("entra/local", c => graph.Write("entra/west", c));
                west["backends"] = ExampleGraph.Mappings("alpha");
            });
        });
    }

    // Chromium sees canonical HTTPS origins. Forward consecutive browser requests to
    // different replicas, retaining browser-managed cookies and CSRF headers.
    private async Task<WebApplication> AlternatingIngress(HttpClient left, HttpClient right, bool splitAtResume = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0,
            l => l.UseHttps(Path.Combine(graph.Secrets, "oauth_signing.pfx"))));
        var app = builder.Build();
        var counter = 0;
        app.Run(async context =>
        {
            var incoming = context.Request;
            // Only the fixture replica substitutes the identity provider. A packaged
            // peer can take over at the one-use handoff without any test hooks.
            var target = splitAtResume
                ? (incoming.Path.StartsWithSegments("/entra/resume") || incoming.Path.StartsWithSegments("/art") ||
                    HttpMethods.IsPost(incoming.Method) ? right : left)
                : (Interlocked.Increment(ref counter) % 2 == 0 ? left : right);
            using var request = new HttpRequestMessage(new HttpMethod(incoming.Method), incoming.Path + incoming.QueryString);
            request.Headers.Host = incoming.Host.Value;
            foreach (var key in new[] { "Cookie", "Origin", "Referer" })
                if (incoming.Headers.TryGetValue(key, out var values))
                    request.Headers.TryAddWithoutValidation(key, values.ToArray());
            if (HttpMethods.IsPost(incoming.Method))
            {
                request.Content = new StreamContent(incoming.Body);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", incoming.ContentType);
            }
            using var response = await target.SendAsync(request, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            foreach (var key in new[] { "Set-Cookie", "Location", "Referrer-Policy", "Content-Security-Policy", "Cache-Control" })
                if (response.Headers.TryGetValues(key, out var values))
                    context.Response.Headers[key] = values.ToArray();
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        await app.StartAsync(Ct);
        return app;
    }

    private static async Task ChooseConnectionAction(IPage tab, string action)
    {
        if (action == "replace")
            await tab.GetByText("Manage connection", new() { Exact = true }).ClickAsync();
        var value = action is "fail" or "replace" ? "connect" : action;
        await tab.Locator($"button[value='{value}']").ClickAsync();
    }

    [Fact]
    public async Task WizardBrowserSeparatesClientsUsersPortalsAndBackendsAtOneEndpoint()
    {
        SharedGraph();
        graph.Edit("backends/alpha", b => b["tools"]!["allow"] = new JsonArray("search", "read"));
        graph.Edit("portals/cloudflare-mcp", p => p["backends"]![0] = JsonNode.Parse("""{"name":"alpha","tools":{"deny":["read"]}}"""));
        graph.Edit("portals/west", p => p["backends"]![0] = JsonNode.Parse("""{"name":"alpha","connection":"west","tools":{"allow":["read"]}}"""));
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "read") };
        await target.StartAsync();
        using var oauth = new IndependentProvider { Revocation = RevokeEndpoint };
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        foreach (var app in new[] { left, right })
        {
            oauth.Attach(app);
            foreach (var backend in new[] { "alpha", "middle", "beta" })
                target.Attach(app, backend);
        }
        using var a = Http(left);
        using var b = Http(right);
        using var west = Http(right);
        west.DefaultRequestHeaders.Host = "west.example.org";
        await using var ingress = await AlternatingIngress(a, b);
        await using var endpoints = await BrowserEndpoints(oauth);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await Browser(playwright, ingress, endpoints);
        await using var context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        var page = await context.NewPageAsync();
        var independent = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });
        var owner = provider.UserId;
        var otherUser = Guid.NewGuid().ToString();
        var grants = right.Services.GetRequiredService<IGrantStore>();
        IBackendGrant GrantFor(string backend, string client = Client) =>
            grants.Open("cloudflare-mcp", backend, SearchCaller(client));

        async Task<string> Login(IPage tab, string client, string label, string[] actions, string origin = Origin)
        {
            tab.SetDefaultTimeout(7000);
            var parameters = Request(client);
            parameters["redirect_uri"] = WebRedirect;
            parameters["resource"] = origin + "mcp";
            var before = await Sql("""SELECT count(*) FROM "OpenIddictTokens" """);
            await tab.GotoAsync(QueryHelpers.AddQueryString(origin + "authorize", parameters));
            foreach (var (backend, action) in new[] { "alpha", "middle", "beta" }.Zip(actions))
            {
                await tab.GetByRole(AriaRole.Heading, new() { Level = 2, Name = backend }).WaitForAsync();
                Assert.DoesNotContain("seeded-", await tab.ContentAsync());
                if (backend == "alpha")
                {
                    var screen = await tab.InnerTextAsync("main");
                    Assert.Contains(origin == West ? "Tool prefix west_a__" : "Tool prefix a__", screen);
                    Assert.Contains(origin == West ? "Only read." : "Only search.", screen);
                }
                oauth.Registered = "registered-" + backend;
                oauth.Access = $"seeded-{label}-{backend}";
                oauth.Fault = action == "fail" ? "down" : null;
                await ChooseConnectionAction(tab, action);
            }
            var finish = tab.GetByRole(AriaRole.Button, new() { Name = "Finish" });
            await finish.WaitForAsync();
            Assert.Equal(client, await tab.Locator(".route bdi").First.InnerTextAsync());
            Assert.Equal(new Uri(origin).Authority, await tab.Locator(".route bdi").Nth(1).InnerTextAsync());
            Assert.Equal(actions.Count(a => a is "connect" or "replace" or "approve" or "keep"), await tab.Locator(".route li").CountAsync());
            if (actions.Contains("fail"))
                Assert.Contains("Provider unavailable", await tab.InnerTextAsync("main"));
            Assert.DoesNotContain("seeded-", await tab.ContentAsync());
            Assert.Equal(before, await Sql("""SELECT count(*) FROM "OpenIddictTokens" """));
            await finish.ClickAsync();
            await tab.WaitForURLAsync(WebRedirect + "?*");
            var query = QueryHelpers.ParseQuery(new Uri(tab.Url).Query);
            Assert.Equal(origin, query["iss"].ToString());
            return await Redeem(origin == West ? west : b, query["code"].ToString(), client, WebRedirect, origin + "mcp");
        }

        async Task Visible(HttpClient http, string reference, params (string Name, string Label)[] tools)
        {
            target.Messages.Clear();
            var result = await WireBackend.SendAsync(http, reference);
            Assert.Equal(tools.Select(t => t.Name), result["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!));
            foreach (var (name, label) in tools)
            {
                Assert.NotNull((await WireBackend.SendAsync(http, reference, name, arguments: new()))["result"]);
                Assert.Equal("Bearer seeded-" + label, target.Calls.Last().Headers["Authorization"]);
            }
            Assert.Equal(tools.Length, target.Calls.Count());
        }

        var empty = await Login(page, Client, "none", ["skip", "skip", "skip"]);
        await Visible(a, empty);
        Assert.Equal(0, oauth.Exchanges);
        var initial = await Login(page, Client, "one", ["connect", "fail", "connect"]);
        await Visible(a, initial, ("a__search", "one-alpha"), ("b__read", "one-beta"));
        foreach (var id in new[] { "alpha", "beta" })
        {
            var record = (await GrantFor(id).ReadAsync(Ct))!;
            Assert.Equal(TimeSpan.FromHours(id == "alpha" ? 24 : 8), record.Deadline - record.AuthorizedAt);
        }
        Assert.Null(await GrantFor("middle").ReadAsync(Ct));
        var secondToken = await Login(page, SecondClient, "two", ["approve", "skip", "skip"]);
        await Visible(b, secondToken, ("a__search", "one-alpha"));
        var all = await Login(page, Client, "new", ["replace", "connect", "keep"]);
        await Visible(a, all, ("a__search", "new-alpha"), ("b__read", "one-beta"), ("m__search", "new-middle"));
        Assert.False((await GrantFor("alpha", SecondClient).ReadAsync(Ct))!.Approved);
        await Visible(b, secondToken);
        var shared = await Login(page, SecondClient, "second", ["approve", "skip", "skip"]);
        await Visible(a, shared, ("a__search", "new-alpha"));
        var western = await Login(page, Client, "west", ["connect"], West);
        target.Messages.Clear();
        foreach (var (http, token, denied) in new[] { (west, western, "west_a__search"), (west, western, "a__search"), (a, shared, "a__read") })
            Assert.NotNull((await WireBackend.SendAsync(http, token, denied))["error"]);
        Assert.Empty(target.Messages);
        provider.UserId = otherUser;
        var another = await Login(independent, Client, "third", ["connect", "skip", "skip"]);
        provider.UserId = owner;
        var pendingTab = await page.Context.NewPageAsync();
        var pendingRequest = Request();
        pendingRequest["redirect_uri"] = WebRedirect;
        await pendingTab.GotoAsync(QueryHelpers.AddQueryString(Origin + "authorize", pendingRequest));
        await pendingTab.Locator("button[value='keep']").WaitForAsync();
        await page.GotoAsync(Origin + "connections");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out cli — newest" }).ClickAsync();
        await page.GetByText("Signed out", new() { Exact = false }).WaitForAsync();
        await List(a, all, HttpStatusCode.Unauthorized);
        await List(b, all, HttpStatusCode.Unauthorized);
        await Visible(west, western, ("west_a__read", "west-alpha"));
        await Visible(a, shared, ("a__search", "new-alpha"));
        var back = await Login(page, Client, "retained", ["keep", "withdraw", "keep"]);
        // Signing back in restores the principal cookie. The old tab must still be fenced.
        await pendingTab.Locator("button[value='keep']").ClickAsync();
        await pendingTab.GetByText("Restart login", new() { Exact = false }).WaitForAsync();
        await Visible(b, back, ("a__search", "new-alpha"), ("b__read", "one-beta"));
        Assert.False((await GrantFor("middle").ReadAsync(Ct))!.Approved);
        oauth.Registered = "registered-alpha";
        oauth.Revoke = async ct =>
        {
            // A provider waiting for the local delete must not block behind a database lock.
            Assert.Null(await GrantFor("alpha").ReadAsync(ct).WaitAsync(TimeSpan.FromSeconds(2), ct));
            return Rejection(HttpStatusCode.ServiceUnavailable, "seeded-revocation-error");
        };
        await page.GotoAsync(Origin + "connections");
        await (await ConfirmDisconnect(page, "alpha/default")).ClickAsync();
        await page.GetByText("Provider revocation unavailable", new() { Exact = false }).WaitForAsync();
        Assert.Equal(FirstRefresh, Assert.Single(oauth.Revoked));
        Assert.DoesNotContain("seeded-", await page.ContentAsync());
        foreach (var client in new[] { Client, SecondClient })
            Assert.Null(await GrantFor("alpha", client).ReadAsync(Ct));
        await Visible(b, back, ("b__read", "one-beta"));
        await Visible(a, shared);
        foreach (var token in new[] { back, shared })
        {
            var result = await WireBackend.SendAsync(a, token, "a__search", arguments: new());
            Assert.Contains("reconnect", result["error"]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Empty(target.Calls);
        await Visible(west, western, ("west_a__read", "west-alpha"));
        await Visible(b, another, ("a__search", "third-alpha"));
        Assert.Equal(4L, await Sql("SELECT count(*) FROM backend_auth.named_grants"));
    }
}

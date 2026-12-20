using System.Net;
using System.Text.Json.Nodes;
using MCPGateway.Backends;
using MCPGateway.Core;
using MCPGateway.Gateway;
using MCPGateway.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogPolicyExcludesDeniedInvalidAndAmbiguousNamesAcrossPages(bool allowAll)
    {
        var longest = new string('x', 122);
        graph.Edit("backends/search", f =>
        {
            f["settings"]!["allowAll"] = allowAll;
            f["settings"]!["allow"] = new JsonArray("search", "delete", "repeated", longest, longest + "x");
        });
        var first = WireBackend.ToolData("search", "delete", "repeated", longest, longest + "x", "bad/name", "bad name", "é");
        var second = WireBackend.ToolData("Search", "repeated", "new", "nested__part");
        await using var target = new WireBackend
        {
            Page = (message, _) => Task.FromResult(message.Body["params"]?["cursor"] == null
                ? "{\"tools\":" + first + ",\"nextCursor\":\"seeded-private\"}"
                : "{\"tools\":" + second + "}")
        };
        await using var portal = await StartCatalog(target, "search");
        using var client = BackendHttp(portal);
        var token = Token();
        var names = Names(await WireBackend.SendAsync(client, token));
        Assert.Equal(allowAll
            ? ["find__Search", "find__nested__part", "find__new", "find__search", "find__" + longest]
            : new[] { "find__search", "find__" + longest }, names);
        Assert.Contains(target.Messages, m => (string?)m.Body["params"]?["cursor"] == "seeded-private");

        foreach (var name in new[] { "delete", "repeated", longest + "x", "absent" })
            Assert.NotNull((await WireBackend.SendAsync(client, token, "find__" + name))["error"]);
        Assert.Empty(target.Calls);
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__" + longest))["result"]);
        Assert.Equal(longest, (string?)Assert.Single(target.Calls).Body["params"]!["name"]);
    }

    [Fact]
    public async Task CatalogDefaultDenyRejectsEveryToolBeforeDispatch()
    {
        graph.Edit("backends/search", f => f["settings"]!.AsObject().Remove("allow"));
        await using var target = new WireBackend();
        await using var portal = await StartCatalog(target, "search");
        using var client = BackendHttp(portal);
        var token = Token();
        Assert.Empty(Names(await WireBackend.SendAsync(client, token)));
        Assert.NotNull((await WireBackend.SendAsync(client, token, "find__search"))["error"]);
        Assert.Empty(target.Calls);
    }

    [Fact]
    public async Task CatalogPagesAreBoundToPortalPrincipalClientCredentialsAndEffectiveTools()
    {
        WireBackend.Relay(graph);
        graph.Edit("portals/west", p => p["apiAudiences"] = new JsonArray(Api));
        graph.Edit("backends/search", f => f["settings"]!["allowAll"] = true);
        var tools = Enumerable.Range(0, 201).Select(i => $"item{i:D3}").ToArray();
        await using var target = new WireBackend { Tools = WireBackend.ToolData(tools.Reverse()) };
        await using var portal = await StartCatalog(target, "search");
        using var east = BackendHttp(portal);
        using var west = BackendHttp(portal);
        west.DefaultRequestHeaders.Host = "west.example.org";
        var id = Guid.NewGuid().ToString();
        var token = Token(p => p["oid"] = id);
        const string credential = "seeded-relay";
        var first = await WireBackend.SendAsync(east, token, credential: credential);
        var cursor = (string)first["result"]!["nextCursor"]!;
        Assert.InRange(cursor.Length, 1, 1024);
        target.Tools = WireBackend.ToolData(tools);
        var renewed = Token(p => { p["oid"] = id; p["jti"] = "renewed"; });
        var second = await WireBackend.SendAsync(east, renewed, credential: credential, cursor: cursor, legacy: true);
        var next = (string)second["result"]!["nextCursor"]!;
        var last = await WireBackend.SendAsync(east, token, credential: credential, cursor: next);
        Assert.Null(last["result"]!["nextCursor"]);
        Assert.Equal(100, Names(first).Length);
        Assert.Equal(100, Names(second).Length);
        Assert.Equal(tools.Select(name => "find__" + name), Names(first).Concat(Names(second)).Concat(Names(last)));
        Assert.Equal(3, target.Messages.Count(m => m.Method == "tools/list"));

        async Task Reject(HttpClient client, string bearer, string? field, string invalid)
        {
            var result = await WireBackend.SendAsync(client, bearer, credential: field, cursor: invalid);
            Assert.Equal(-32602, (int)result["error"]!["code"]!);
            Assert.Contains("List tools again", (string?)result["error"]!["message"]);
        }

        await Reject(west, token, credential, cursor);
        await Reject(east, Token(), credential, cursor);
        await Reject(east, Token(p => { p["oid"] = id; p["azp"] = Other; }), credential, cursor);
        await Reject(east, Token(p => p["oid"] = id, application: true), credential, cursor);
        await Reject(east, token, credential, cursor[..^2] + (cursor[^2] == 'A' ? "B" : "A") + cursor[^1]);
        await Reject(east, token, credential, new string('x', 1025));
        await Reject(east, token, null, cursor);
        await Reject(east, token, "seeded-changed", cursor);
        target.Tools = target.Tools.Replace("\"name\":\"item200\"", "\"name\":\"item200\",\"description\":\"Changed\"", StringComparison.Ordinal);
        await Reject(east, token, credential, cursor);
        Assert.Empty(Names(await WireBackend.SendAsync(east, token)));
        Assert.Empty(target.Calls);
    }

    [Fact]
    public async Task CatalogCursorExpiresAtTheDeadline()
    {
        graph.Edit("backends/search", f => f["settings"]!["allowAll"] = true);
        await using var target = new WireBackend { Tools = WireBackend.ToolData(Enumerable.Range(0, 101).Select(i => "tool" + i)) };
        await using var portal = await StartCatalog(target, "search");
        var context = new DefaultHttpContext();
        context.Features.Set(graph.Load().Portals["east.example.org"]);
        var now = DateTimeOffset.UtcNow;
        context.Features.Set(new CallerContext(new("example", false, Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            Guid.NewGuid(), null, now.AddHours(1), [], [], []));
        var protection = new EphemeralDataProtectionProvider();
        var accessor = new HttpContextAccessor { HttpContext = context };
        ToolGateway At(int seconds) => new(accessor, portal.Services.GetRequiredService<BackendClient>(),
            portal.Services.GetRequiredService<CatalogHealth>(), protection, new Clock(now.AddSeconds(seconds)));
        var cursor = (await At(0).ListAsync(null, Cancellation)).NextCursor;
        Assert.Single((await At(119).ListAsync(new() { Cursor = cursor }, Cancellation)).Tools);
        var error = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await At(120).ListAsync(new() { Cursor = cursor }, Cancellation));
        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
    }

    [Fact]
    public async Task CatalogTelemetryReportsPartialFailureWithoutLeakingPagingState()
    {
        AddBackend("second", "s", "read");
        WireBackend.Relay(graph);
        graph.Edit("backends/search", f => f["settings"]!["allowAll"] = true);
        graph.Edit("portals/east", p => p["backends"] = new JsonArray("search", "second"));
        await using var target = new WireBackend { Tools = WireBackend.ToolData(Enumerable.Range(0, 101).Select(i => "private-tool" + i)) };
        await using var failing = new WireBackend { FailOn = "tools/list", Status = 503 };
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        await target.StartAsync();
        await failing.StartAsync();
        var token = Token();
        string cursor;
        var output = Console.Out;
        var errors = Console.Error;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            Console.SetError(capture);
            await using var portal = Create("--OTEL_EXPORTER_OTLP_ENDPOINT", receiver.Endpoint);
            target.Attach(portal);
            failing.Attach(portal, "second");
            await portal.StartAsync(Cancellation);
            using var client = BackendHttp(portal);
            var first = await WireBackend.SendAsync(client, token, credential: "seeded-access");
            cursor = (string)first["result"]!["nextCursor"]!;
            Assert.Single(Names(await WireBackend.SendAsync(client, token, credential: "seeded-access", cursor: cursor)));
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }
        foreach (var text in new[] { capture.ToString(), receiver.Raw })
        {
            Assert.Contains("BackendDiscovery", text);
            Assert.Contains("Unavailable", text);
            Assert.DoesNotContain("seeded-", text);
            Assert.DoesNotContain("private-tool", text);
            Assert.DoesNotContain(cursor, text);
            Assert.DoesNotContain(token, text);
        }
    }

    [Fact]
    public async Task CatalogUnauthorizedListAndDirectCallNeverContactAssignedBackends()
    {
        AddBackend("second", "s", "search");
        await using var target = new WireBackend();
        await using var portal = await StartCatalog(target, "search", "second");
        using var client = BackendHttp(portal);
        foreach (var name in new[] { null, "find__search", "s__search" })
        {
            await WireBackend.SendAsync(client, Token(p => p["scp"] = "list"), name, expected: HttpStatusCode.Forbidden);
            await WireBackend.SendAsync(client, Token(p => p["aud"] = Other), name, expected: HttpStatusCode.Unauthorized);
        }
        Assert.Empty(target.Messages);
    }
}

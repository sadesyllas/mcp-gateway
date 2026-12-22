using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

// Independent Kestrel wire peer. Only the last socket hop is diverted to
// loopback, after endpoint validation and header construction.
internal sealed class WireBackend : IAsyncDisposable
{
    internal sealed record Message(string Host, string Path, Dictionary<string, string> Headers, JsonNode Body)
    {
        internal string Method => (string?)Body["method"] ?? "hook";
    }

    private readonly WebApplication server;
    internal ConcurrentQueue<Message> Messages { get; } = new();
    internal IEnumerable<Message> Calls => Messages.Where(m => m.Method == "tools/call");
    internal int Status { get; set; }
    internal string FailOn { get; set; } = "tools/call";
    internal bool Legacy { get; set; }
    internal Func<Message, CancellationToken, Task<string>>? Page { get; set; }
    internal bool EventStream { get; set; }
    internal Func<Message, int, string?>? Reply { get; set; }
    internal Func<Message, HttpContext, int, Task<bool>>? Intercept { get; set; }
    internal int ResponseBytes;
    internal bool Stall { get; set; }
    internal TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string Tools { get; set; } = """
        [{"name":"search","description":"Search records","inputSchema":{"type":"object","properties":{
            "site":{"type":"string","x-mcp-header":"Site"}}},"annotations":{"readOnlyHint":true},
            "outputSchema":{"type":"object","properties":{"count":{"type":"integer"}}}},
         {"name":"read","inputSchema":{"type":"object","properties":{"bad":{"type":"wrong"}}}},
         {"name":"new","inputSchema":{"type":"object"}}]
        """;

    private readonly X509Certificate2? pin;
    internal IEnumerable<Message> Hooks => Messages.Where(m => m.Method == "hook");

    internal WireBackend(bool https = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        if (https)
        {
            using var key = ECDsa.Create();
            var cert = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
            pin = cert.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(pin)));
        }
        server = builder.Build();
        if (!https)
            server.Urls.Add("http://127.0.0.1:0");
        server.Run(Respond);
    }

    internal Task StartAsync() => server.StartAsync(TestContext.Current.CancellationToken);

    internal HttpClient Direct() => new(new HttpClientHandler { UseCookies = false })
    {
        BaseAddress = new Uri(Assert.Single(server.Urls))
    };

    internal void Attach(WebApplication portal, string id = "search")
    {
        AttachHandler(portal, "Backend:" + id);
        if (pin != null)
            AttachHandler(portal, "Hooks:" + id);
    }

    private void AttachHandler(WebApplication portal, string name)
    {
        var address = new Uri(Assert.Single(server.Urls));
        var options = portal.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        options.HttpMessageHandlerBuilderActions.Add(builder =>
        {
            var sockets = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
            Assert.NotNull(sockets.ConnectCallback);
            sockets.ConnectCallback = null;
            if (pin != null)
                sockets.SslOptions.RemoteCertificateValidationCallback = (_, peer, _, _) => pin.Equals(peer);
            builder.AdditionalHandlers.Add(new Loopback(address));
        });
    }

    internal sealed class Loopback(Uri address) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Host = request.RequestUri!.Authority;
            request.RequestUri = new Uri(address, request.RequestUri.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private async Task Respond(HttpContext http)
    {
        var ct = http.RequestAborted;
        var request = http.Request;
        var body = await JsonNode.ParseAsync(request.Body, cancellationToken: ct);
        var message = new Message(request.Host.Value!, request.Path + request.QueryString,
            request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body!);
        if (pin != null && (!request.IsHttps || request.Method != "POST" || !request.HasJsonContentType()))
            throw new InvalidDataException();
        Messages.Enqueue(message);
        http.Response.Headers.SetCookie = "session=seeded-backend-cookie";
        if (message.Method == "tools/call")
        {
            Dispatched.TrySetResult();
            if (Stall)
            {
                using var registered = ct.Register(() => Cancelled.TrySetResult());
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }
        if (Intercept != null && await Intercept(message, http, Calls.Count()))
            return;
        if (message.Method == "hook")
        {
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync("""{"success":true}""", ct);
            return;
        }
        if (message.Method == FailOn && Status != 0)
        {
            http.Response.StatusCode = Status;
            http.Response.Headers.WWWAuthenticate = "Bearer realm=seeded-provider";
            http.Response.Headers.Location = "/seeded-redirect";
            await http.Response.WriteAsync("seeded-error", ct);
            return;
        }
        if (message.Method == "notifications/initialized")
        {
            http.Response.StatusCode = 202;
            return;
        }
        var result = Reply?.Invoke(message, Calls.Count()) ?? message.Method switch
        {
            "server/discover" when Legacy => """
                {"serverInfo":{"name":"older","version":"1"},"supportedVersions":["2025-11-25"],
                "capabilities":{"tools":{}},"ttlMs":0,"cacheScope":"private"}
                """,
            "initialize" => """
                {"protocolVersion":"2025-11-25","serverInfo":{"name":"older","version":"1"},"capabilities":{"tools":{}}}
                """,
            "server/discover" => """
                {"serverInfo":{"name":"independent","version":"1"},"supportedVersions":["2026-07-28"],
                "capabilities":{"tools":{}},"ttlMs":0,"cacheScope":"private"}
                """,
            "tools/list" when Page != null => await Page(message, ct),
            "tools/list" => "{\"tools\":" + Tools + "}",
            "tools/call" => """{"content":[{"type":"text","text":"found one"}],"structuredContent":{"count":1}}""",
            _ => throw new InvalidOperationException()
        };
        var json = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = body!["id"]!.DeepClone(), ["result"] = JsonNode.Parse(result) };
        http.Response.ContentType = EventStream ? "text/event-stream" : "application/json";
        var text = EventStream ? $"event: message\ndata: {json.ToJsonString()}\n\n" : json.ToJsonString();
        Interlocked.Add(ref ResponseBytes, Encoding.UTF8.GetByteCount(text));
        await http.Response.WriteAsync(text, ct);
    }

    internal static string ToolData(params IEnumerable<string> names) =>
        JsonSerializer.Serialize(names.Select(name => new { name, inputSchema = new { type = "object" } }));

    internal static void Relay(ExampleGraph graph)
    {
        graph.Edit("backends/search", f => f["auth"] = JsonNode.Parse("""
            {"mode":"opaqueHeaderRelay","headers":[{"name":"X-Mode","value":"read,only"}],
             "mappings":[{"from":"X-Backend-Token","to":"Authorization","prefix":"Bearer ","required":true},
                         {"from":"X-Workspace","to":"X-Site","required":false}]}
            """));
    }

    internal static async Task<JsonNode> SendAsync(HttpClient client, string token, string? name = null,
        string? credential = null, string? workspace = null, Action<HttpRequestMessage>? change = null, CancellationToken? ct = null,
        JsonObject? arguments = null, HttpStatusCode expected = HttpStatusCode.OK, bool legacy = false, string? cursor = null,
        Action<JsonObject>? edit = null, int id = 13, bool discover = false, Func<string, string>? rewrite = null)
    {
        var method = discover ? "server/discover" : name == null ? "tools/list" : "tools/call";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("Authorization", "Bearer " + token);
        if (!legacy)
            request.Headers.Add("MCP-Method", method);
        request.Headers.Add("MCP-Protocol-Version", legacy ? "2025-11-25" : "2026-07-28");
        request.Headers.Add("Cookie", "session=seeded-client-cookie");
        request.Headers.Add("X-Unmapped", "seeded-unmapped");
        if (credential != null)
            request.Headers.TryAddWithoutValidation("X-Backend-Token", credential);
        if (workspace != null)
            request.Headers.TryAddWithoutValidation("X-Workspace", workspace);
        var args = new JsonObject
        {
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                ["other"] = "seeded-client-meta"
            }
        };
        if (cursor != null)
            args["cursor"] = cursor;
        if (legacy)
            args.Remove("_meta");
        if (name != null)
        {
            if (!legacy)
            {
                request.Headers.Add("MCP-Name", name);
                if (arguments == null)
                    request.Headers.Add("Mcp-Param-Site", "north");
            }
            args["name"] = name;
            args["arguments"] = arguments ?? new JsonObject { ["site"] = "north", ["q"] = "seeded-query" };
        }
        edit?.Invoke(args);
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = args });
        request.Content = new StringContent(rewrite?.Invoke(json) ?? json, Encoding.UTF8, "application/json");
        change?.Invoke(request);
        var cancellation = ct ?? TestContext.Current.CancellationToken;
        using var response = await client.SendAsync(request, cancellation);
        var raw = await response.Content.ReadAsStringAsync(cancellation);
        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("seeded-", response.Headers + raw);
        Assert.DoesNotContain(token, response.Headers + raw);
        if (expected == HttpStatusCode.TooManyRequests)
        {
            Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
            return new JsonObject();
        }
        if (expected is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable)
        {
            Assert.Empty(raw);
            return new JsonObject();
        }
        return JsonNode.Parse(raw.StartsWith('{') ? raw : raw.Split('\n').Single(line => line.StartsWith("data:"))[5..])!;
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        pin?.Dispose();
    }
}

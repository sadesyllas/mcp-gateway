using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MCPGateway.Observability;
using Microsoft.AspNetCore.Builder;
using Xunit;
using static MCPGateway.Portal.Host.Tests.OtlpReceiver;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class EntraTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorrelateOnlyAllowedFieldsAcrossConsoleAndOtlp(bool rejectStartup)
    {
        await using var receiver = new OtlpReceiver(rejectStartup: rejectStartup);
        await receiver.StartAsync();
        const string trace = "ebe09e1f98f45ffdacdd716d5410e4a5";
        const string parent = "882eb6b57db724b3";
        var token = Token();
        var output = Console.Out;
        var errors = Console.Error;
        using var capture = new StringWriter();
        using var diagnostics = new StringWriter();
        try
        {
            Console.SetOut(capture);
            Console.SetError(diagnostics);
            await using var portal = Create("--OTEL_EXPORTER_OTLP_ENDPOINT", receiver.Endpoint);
            portal.MapPost("/failure/{id}", () =>
            {
                Activity.Current?.SetTag("seeded-tag", "seeded-value");
                return Task.FromException(new HttpRequestException("seeded-exception"));
            });
            await portal.StartAsync(Cancellation);
            var url = Assert.Single(portal.Urls);
            await List(HttpStatusCode.OK, token, change: request =>
            {
                request.RequestUri = new Uri(url + "/mcp?code=seeded-code&state=seeded-state");
                request.Headers.Add("traceparent", $"00-{trace}-{parent}-01");
                request.Headers.Add("tracestate", "key=seeded-tracestate");
                request.Headers.Add("baggage", "key=seeded-baggage");
                request.Headers.Add("X-Backend-Token", "seeded-header");
                request.Content = new StringContent("""
                    {"jsonrpc":"2.0","id":13,"method":"tools/list","params":{"_meta":{
                    "io.modelcontextprotocol/protocolVersion":"2026-07-28",
                    "io.modelcontextprotocol/clientCapabilities":{},"test":"seeded-payload"}}}
                    """, Encoding.UTF8, "application/json");
            });
            void Route(HttpRequestMessage request) => request.RequestUri = new Uri(url + "/mcp");
            await List(HttpStatusCode.NotFound, token, "seeded-host.example.org", Route);
            await List(HttpStatusCode.Unauthorized, "seeded-credential", change: Route);
            await List(HttpStatusCode.Forbidden, Token(p => p.Remove("groups")), change: Route);
            await List(HttpStatusCode.InternalServerError, change: request =>
                request.RequestUri = new Uri(url + "/failure/seeded-path?code=seeded-code"));
        }
        finally
        {
            Console.SetError(errors);
            Console.SetOut(output);
        }

        var console = capture.ToString();
        Assert.Contains("MCPGateway", receiver.Raw);
        foreach (var value in new[] { "seeded-", token, Tenant, Client, Api, "alias.example.org", receiver.Endpoint })
            Assert.DoesNotContain(value, console + diagnostics + receiver.Raw);

        var events = console.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.Contains(events, e => (string?)e["Properties"]!["status"] == "enabled");
        var list = Assert.Single(events, e => (string?)e["Properties"]!["operation"] == "List");
        Assert.Equal(trace, (string?)list["TraceId"]);
        var span = Convert.FromHexString((string)list["SpanId"]!);
        var logs = receiver.Records("logs").Where(record => Fields(record, 9).Any()).ToArray();
        var spans = receiver.Records("traces").ToArray();
        var record = Assert.Single(logs, row => Fields(row, 10).Any(id => id.SequenceEqual(span)));
        Assert.Equal(Convert.FromHexString(trace), Assert.Single(Fields(record, 9)));
        var exported = Assert.Single(spans, row => Fields(row, 2).Any(id => id.SequenceEqual(span)));
        Assert.Equal(Convert.FromHexString(trace), Assert.Single(Fields(exported, 1)));
        Assert.Equal("List", Text(exported, 5));
        Assert.Contains(spans, row => Fields(row, 4).Any(id => id.SequenceEqual(Convert.FromHexString(parent))));
        foreach (var (operation, outcome) in new[] { ("Routing", "Rejected"), ("DirectAuthentication", "Unauthorized"),
            ("Policy", "Forbidden"), ("Http", "Error"), ("List", "Success") })
        {
            Assert.Contains(logs, row => Attributes(row, 6)["operation"] == operation && Attributes(row, 6)["outcome"] == outcome);
            Assert.Contains(spans, row => Text(row, 5) == operation && Attributes(row, 9)["outcome"] == outcome);
        }

        var metrics = receiver.Records("metrics").ToArray();
        foreach (var name in new[] { "portal.operations", "portal.operation.duration", "portal.active" })
            Assert.Contains(metrics, row => Text(row, 1) == name);
        var losses = new HashSet<string>();
        foreach (var row in metrics)
        {
            var histogram = Text(row, 1) == "portal.operation.duration";
            var points = Fields(Assert.Single(Fields(row, histogram ? 9 : 7)), 1);
            Assert.NotEmpty(points);
            foreach (var point in points)
            {
                var labels = Attributes(point, histogram ? 9 : 7);
                if (Text(row, 1) == "portal.telemetry.dropped")
                {
                    Assert.Single(labels);
                    Assert.Contains(labels["signal"], new[] { "logs", "traces", "metrics", "console" });
                    losses.Add(labels["signal"]);
                    continue;
                }
                Assert.Contains(Text(row, 1), new[] { "portal.operations", "portal.operation.duration", "portal.active" });
                Assert.Contains(labels["operation"], Enum.GetNames<Operation>());
                if (Text(row, 1) == "portal.active")
                    Assert.Single(labels);
                else
                {
                    Assert.Equal(3, labels.Count);
                    Assert.Contains(labels["portal"], new[] { "unknown", "east" });
                    Assert.Contains(labels["outcome"], Enum.GetNames<Outcome>());
                }
            }
        }
        if (rejectStartup)
            Assert.Contains("logs", losses);
    }

    [Fact]
    public async Task StalledCollectorCannotBlockAuthenticationOrFillAnUnboundedQueue()
    {
        await using var receiver = new OtlpReceiver(stall: true);
        await receiver.StartAsync();
        await using (var portal = Create("--OTEL_EXPORTER_OTLP_ENDPOINT", receiver.Endpoint))
        {
            await portal.StartAsync(Cancellation);
            await receiver.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            var url = Assert.Single(portal.Urls);
            var token = Token();
            await Parallel.ForEachAsync(Enumerable.Range(0, 160), new ParallelOptions
            {
                MaxDegreeOfParallelism = 8,
                CancellationToken = Cancellation
            }, async (_, _) => await List(HttpStatusCode.OK, token, change: request => request.RequestUri = new Uri(url + "/mcp")));
            receiver.Release.TrySetResult();
        }
        Assert.Contains(receiver.Records("metrics"), metric => Text(metric, 1) == "portal.telemetry.dropped");
    }
}

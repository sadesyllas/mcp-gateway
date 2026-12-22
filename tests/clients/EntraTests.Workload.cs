using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

// Compiled only in the isolated client check. No real tenant or provider is reachable.
public sealed partial class EntraTests
{
    [Fact]
    public async Task IsolatedWorkloadClients()
    {
        graph.Edit("portals/east", p => p["backends"] = ExampleGraph.Mappings("search"));
        await using var target = new WireBackend { Tools = WireBackend.ToolData("search", "blocked") };
        await using var portal = Create("--Kestrel:Certificates:Default:Path", "/tmp/local.pfx",
            "--urls", "https://127.0.0.1:443");
        await target.StartAsync();
        target.Attach(portal);
        portal.Use(async (context, next) =>
        {
            // Capture protocol evidence from authorized test requests only, never headers or payloads.
            var request = context.Request;
            if (request.Path == "/mcp" && HttpMethods.IsPost(request.Method))
            {
                request.EnableBuffering();
                var body = await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
                request.Body.Position = 0;
                var version = request.Headers["MCP-Protocol-Version"].FirstOrDefault() ??
                    (string?)body?["params"]?["protocolVersion"];
                var inputs = body?["params"]?["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["elicitation"];
                var method = (string?)body?["method"];
                if (method is "initialize" or "server/discover" or "tools/list" or "tools/call" &&
                    version is "2025-06-18" or "2025-11-25" or "2026-07-28")
                    Console.WriteLine($"Observed {method} {version} elicitation-present={inputs is not null}");
            }
            await next();
        });
        await portal.StartAsync(Cancellation);
        var client = new ProcessStartInfo("/tmp/py/bin/python", "/source/tests/clients/workload.py");
        client.Environment["SYNTHETIC_WORKLOAD"] = Token(application: true);
        using var process = Process.Start(client)!;
        await process.WaitForExitAsync(Cancellation);
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(3, target.Calls.Count());
        Assert.All(target.Calls, call => Assert.Equal("search", (string?)call.Body["params"]!["name"]));
    }
}

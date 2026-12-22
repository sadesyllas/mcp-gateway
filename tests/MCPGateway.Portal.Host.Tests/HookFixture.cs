using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

internal static class HookFixture
{
    internal const string Before = "/seeded-check";
    internal const string After = "/seeded-release";
    internal const string Allow = """{"success":true}""";
    internal const string Deny = """{"success":false,"message":"Export is restricted."}""";
    internal const string Success = """{"content":[{"type":"text","text":"found one"}],"structuredContent":{"count":1}}""";
    internal const string Pending = """{"resultType":"input_required"}""";

    internal static void Enable(ExampleGraph graph, bool before = true, bool after = true, string id = "search")
    {
        if (before || after)
            graph.Edit("backends/" + id, b =>
            {
                var hooks = new JsonObject();
                if (before)
                    hooks["before"] = "https://policy.example.org" + Before;
                if (after)
                    hooks["after"] = "https://release.example.org" + After;
                b["hooks"] = hooks;
            });
    }

    internal static void Check(WireBackend.Message hook, WireBackend.Message call, string? response,
        string portal = "east", string backend = "search")
    {
        Assert.Equal(response == null ? Before : After, hook.Path);
        Assert.Equal(response == null ? "policy.example.org" : "release.example.org", hook.Host);
        Assert.All(hook.Headers.Keys, h => Assert.Contains(h, new[] { "Host", "Content-Length", "Content-Type" }));
        Assert.True(Guid.TryParseExact((string?)call.Body["id"], "N", out _));
        var expected = new JsonObject
        {
            ["id"] = call.Body["id"]!.DeepClone(),
            ["portalId"] = portal,
            ["backendId"] = backend,
            ["tool"] = "search",
            ["arguments"] = JsonNode.Parse("""{"site":"north","q":"seeded-query"}""")
        };
        if (response != null)
            expected["response"] = JsonNode.Parse(response);
        Assert.True(JsonNode.DeepEquals(expected, hook.Body), hook.Body.ToString());
    }

    internal static void Error(JsonNode response, bool before, bool denied, int id = 13)
    {
        var message = denied ? "Export is restricted." : before ? "Tool request blocked." : "Tool response withheld.";
        var expected = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = before ? -32010 : -32011, ["message"] = message }
        };
        Assert.True(JsonNode.DeepEquals(expected, response), response.ToString());
    }

    internal static void Signals(OtlpReceiver receiver, string name, params string[] outcomes)
    {
        var duration = Assert.Single(receiver.Records("metrics"), row => OtlpReceiver.Text(row, 1) == "portal.operation.duration");
        var points = OtlpReceiver.Fields(Assert.Single(OtlpReceiver.Fields(duration, 9)), 1).ToArray();
        foreach (var outcome in outcomes)
        {
            Assert.Contains(receiver.Records("logs"), r => OtlpReceiver.Attributes(r, 6).GetValueOrDefault("operation") == name &&
                OtlpReceiver.Attributes(r, 6)["outcome"] == outcome);
            Assert.Contains(receiver.Records("traces"), r => OtlpReceiver.Text(r, 5) == name &&
                OtlpReceiver.Attributes(r, 9)["outcome"] == outcome);
            Assert.Contains(points, p => OtlpReceiver.Attributes(p, 9)["operation"] == name &&
                OtlpReceiver.Attributes(p, 9)["outcome"] == outcome);
        }
    }
}

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private const string Form = """
        {"method":"elicitation/create","params":{"message":"Choose a color","requestedSchema":{"type":"object",
        "properties":{"color":{"type":"string","enum":["red","blue"]}},"required":["color"]}}}
        """;

    private static string Prompt(int count, string? state)
    {
        var requests = new JsonObject();
        for (var i = 0; i < count; i++)
            requests["seeded-key-" + i] = JsonNode.Parse(Form);
        var result = new JsonObject { ["resultType"] = "input_required", ["inputRequests"] = requests };
        if (state != null)
            result["requestState"] = state;
        return result.ToJsonString();
    }

    private static Task<JsonNode> Call(HttpClient http, string bearer, JsonNode? previous = null,
        int id = 1, Action<JsonObject>? edit = null, string credential = "seeded-relay", string name = "find__search", Func<string, string>? rewrite = null,
        System.Net.HttpStatusCode expected = System.Net.HttpStatusCode.OK) =>
        WireBackend.SendAsync(http, bearer, name, credential, id: id, rewrite: rewrite, expected: expected, edit: p =>
        {
            p["_meta"]!["io.modelcontextprotocol/clientCapabilities"] = JsonNode.Parse(id == 1
                ? """{"elicitation":{},"roots":{},"sampling":{}}""" : """{"elicitation":{"form":{},"url":{}}}""");
            if (previous != null)
            {
                p["requestState"] = previous["requestState"]!.DeepClone();
                var answers = new JsonObject();
                foreach (var request in previous["inputRequests"]!.AsObject())
                {
                    Assert.Contains($"Backend {name.Split("__")[0]}", (string?)request.Value!["params"]!["message"]);
                    answers[request.Key] = answers.Count == 0
                        ? JsonNode.Parse("""{"action":"accept","content":{"color":"red"}}""")
                        : JsonNode.Parse("""{"action":"decline"}""");
                }
                p["inputResponses"] = answers;
            }
            edit?.Invoke(p);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinuationFormsCrossReplicasAndKeepOnlyCurrentFields(bool relay)
    {
        var reference = await Redeem(first, await Code());
        var bearer = relay ? reference : provider.AccessToken!;
        if (relay)
            WireBackend.Relay(graph);
        graph.Edit("portals/cloudflare-mcp", p => p["backends"] = new JsonArray("search"));
        await using var target = new WireBackend
        {
            Reply = (m, n) => m.Method != "tools/call" ? null : n switch
            {
                1 => Prompt(2, "seeded-state"),
                2 => Prompt(1, null),
                3 => """{"resultType":"input_required","requestState":"seeded-next"}""",
                _ => null
            }
        };
        await target.StartAsync();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        target.Attach(a);
        target.Attach(b);
        using var left = Http(a);
        using var right = Http(b);
        var firstStep = (await Call(left, bearer))["result"];
        Assert.NotNull(firstStep);
        Assert.Equal("input_required", (string?)firstStep["resultType"]);
        var secondStep = (await Call(right, bearer, firstStep, 2))["result"];
        Assert.NotNull(secondStep);
        var final = await Call(left, bearer, secondStep, 3);
        Assert.Equal(1, (int)final["result"]!["structuredContent"]!["count"]!);
        var calls = target.Calls.ToArray();
        Assert.Equal(4, calls.Length);
        Assert.Equal(4, calls.Select(c => c.Body["id"]!.ToString()).Distinct().Count());
        Assert.All(calls, c =>
        {
            Assert.Equal("north", c.Headers["Mcp-Param-Site"]);
            Assert.Equal(relay ? "Bearer seeded-relay" : "Bearer seeded-credential", c.Headers["Authorization"]);
            var args = c.Body["params"]!;
            Assert.Equal("seeded-query", (string?)args["arguments"]!["q"]);
            var capabilities = args["_meta"]!["io.modelcontextprotocol/clientCapabilities"]!;
            Assert.Equal("""{"elicitation":{"form":{}}}""", capabilities.ToJsonString());
        });
        var args = calls.Select(c => c.Body["params"]!).ToArray();
        Assert.Equal("seeded-state", (string?)args[1]["requestState"]);
        Assert.Equal("red", (string?)args[1]["inputResponses"]!["seeded-key-0"]!["content"]!["color"]);
        Assert.Equal("decline", (string?)args[1]["inputResponses"]!["seeded-key-1"]!["action"]);
        Assert.Null(args[2]["requestState"]);
        Assert.Single(args[2]["inputResponses"]!.AsObject());
        Assert.Null(args[3]["inputResponses"]);
        Assert.Equal("seeded-next", (string?)args[3]["requestState"]);
    }

    private void EnableForms() => graph.Edit("portals/cloudflare-mcp", p => p["backends"] = new JsonArray("search"));

    private static string? AskOnce(WireBackend.Message m, int _) =>
        m.Method == "tools/call" && m.Body["params"]!["inputResponses"] == null ? Prompt(1, "seeded-state") : null;

    [Fact]
    public async Task ContinuationRejectsForeignBindingsBeforeNetworkAndRevocationBeforeDispatch()
    {
        var token = await Redeem(first, await Code());
        var other = await Redeem(first, await Code(Document), Document);
        var direct = provider.AccessToken!;
        provider.UserId = Guid.NewGuid().ToString();
        await Code();
        var foreign = provider.AccessToken!;
        EnableForms();
        WireBackend.Relay(graph);
        await using var target = new WireBackend { Reply = AskOnce };
        await target.StartAsync();
        await using var a = await StartAsync(graph, provider);
        target.Attach(a);
        using var left = Http(a);
        var step = (await Call(left, token))["result"]!;
        var userStep = (await Call(left, direct))["result"]!;
        var count = target.Messages.Count;
        Assert.NotNull((await Call(left, foreign, userStep, 2))["error"]);
        Assert.NotNull((await Call(left, other, step, 2))["error"]);
        Assert.NotNull((await Call(left, token, step, 2, name: "find__read"))["error"]);
        Assert.NotNull((await Call(left, token, step, 2, p => p["arguments"]!["q"] = "changed"))["error"]);
        Assert.NotNull((await Call(left, direct, userStep, 2, p => p["requestState"] = new string('x', 43)))["error"]);

        using var east = Http(a);
        east.DefaultRequestHeaders.Host = "east.example.org";
        var options = a.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("DirectEntra:east");
        options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(provider.Configuration());
        Assert.NotNull((await Call(east, direct, userStep, 2))["error"]);
        Assert.NotNull((await Call(left, direct, userStep, 2, credential: "seeded-alternate"))["error"]);
        Assert.Equal(count, target.Messages.Count);

        target.Intercept = async (m, _, _) =>
        {
            if (m.Method == "tools/list")
                (await Revoke(left, token)).EnsureSuccessStatusCode().Dispose();
            return false;
        };
        Assert.NotNull((await Call(left, token, step, 2))["error"]);
        Assert.Equal(2, target.Calls.Count());
        target.Intercept = null;
        count = target.Messages.Count;
        async Task Changed(string id = "search")
        {
            await using var changed = await StartAsync(graph, provider);
            target.Attach(changed, id);
            using var right = Http(changed);
            Assert.NotNull((await Call(right, direct, userStep, 2))["error"]);
        }

        graph.Edit("policies/engineering", p => p["anyOf"]![0]!["anyRole"]!.AsArray().Add("NewRole"));
        await Changed();
        graph.Edit("policies/engineering", p => p["anyOf"]![0]!["anyRole"]!.AsArray().RemoveAt(2));
        var search = Path.Combine(graph.Root, "backends/search.json");
        var same = Path.Combine(graph.Root, "backends/same.json");
        File.Move(search, same);
        graph.Edit("backends/same", b => b["id"] = "same");
        foreach (var portal in new[] { "cloudflare-mcp", "east", "west" })
            graph.Edit($"portals/{portal}", p => p["backends"] = new JsonArray("same"));
        await Changed("same");
        Assert.Equal(count, target.Messages.Count);
    }

    [Fact]
    public async Task ContinuationConsumesOnceAndRejectsCrossCallAndInvalidAnswers()
    {
        await Code();
        var token = provider.AccessToken!;
        EnableForms();
        await using var target = new WireBackend { Reply = AskOnce };
        await target.StartAsync();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        target.Attach(a);
        target.Attach(b);
        using var left = Http(a);
        using var right = Http(b);

        var parallel = await Task.WhenAll(Call(left, token), Call(right, token));
        var step = parallel[0]["result"]!;
        var other = parallel[1]["result"]!;
        Assert.NotEqual((string?)step["requestState"], (string?)other["requestState"]);
        Assert.NotNull((await Call(left, token, step, 2, p => p["requestState"] = other["requestState"]!.DeepClone()))["error"]);
        var responses = await Task.WhenAll(Call(left, token, step, 2), Call(right, token, step, 3));
        Assert.Single(responses, r => r["result"] != null);
        Assert.NotNull((await Call(right, token, step, 4))["error"]);
        Assert.Equal(3, target.Calls.Count());

        foreach (var invalid in new[] { "missing", "extra", "type", "enum", "action", "duplicate-id", "capability" })
        {
            var next = (await Call(left, token))["result"]!;
            var count = target.Messages.Count;
            var result = await Call(right, token, next, invalid == "duplicate-id" ? 1 : 2, p =>
            {
                var answers = p["inputResponses"]!.AsObject();
                var answer = answers.First().Value!;
                switch (invalid)
                {
                    case "missing": answers.Clear(); break;
                    case "extra": answers["extra"] = answer.DeepClone(); break;
                    case "type": answer["content"]!["color"] = 4; break;
                    case "enum": answer["content"]!["color"] = "black"; break;
                    case "action": answer["action"] = "other"; break;
                    case "capability": p["_meta"]!["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(); break;
                }
            });
            Assert.NotNull(result["error"]);
            Assert.Equal(count, target.Messages.Count);
        }
        var duplicate = (await Call(left, token))["result"]!;
        var key = duplicate["inputRequests"]!.AsObject().Single().Key;
        var before = target.Messages.Count;
        var rejected = await Call(right, token, duplicate, 2, rewrite: text =>
            text.Replace($"\"{key}\":", $"\"{key}\":{{}},\"{key}\":", StringComparison.Ordinal));
        Assert.NotNull(rejected["error"]);
        Assert.Equal(before, target.Messages.Count);
        var cancel = (await Call(left, token))["result"]!;
        Assert.NotNull((await Call(right, token, cancel, 2, p =>
        {
            var answer = p["inputResponses"]!.AsObject().First().Value!.AsObject();
            answer.Remove("content");
            answer["action"] = "cancel";
        }))["result"]);
        Assert.Equal("cancel", (string?)target.Calls.Last().Body["params"]!["inputResponses"]!["seeded-key-0"]!["action"]);
    }

    [Fact]
    public async Task ContinuationValidatesWholeRequestMapBeforePrompting()
    {
        await Code();
        EnableForms();
        await using var target = new WireBackend();
        await target.StartAsync();
        await using var a = await StartAsync(graph, provider);
        target.Attach(a);
        using var client = Http(a);
        foreach (var invalid in new[]
        {
            """{"method":"roots/list"}""", """{"method":"sampling/createMessage"}""",
            """{"method":"elicitation/create","params":{"mode":"url","message":"visit","url":"https://example.org"}}""",
            Form.Replace("color", "password"), Form.Replace("string", "object"),
            Form.Replace("enum", "$ref"), """{"method":"elicitation/create"}"""
        })
        {
            var result = JsonNode.Parse(Prompt(1, "seeded-private"))!;
            result["inputRequests"]!["other"] = JsonNode.Parse(invalid);
            target.Reply = (m, _) => m.Method == "tools/call" ? result.ToJsonString() : null;
            var response = await Call(client, provider.AccessToken!);
            Assert.NotNull(response["error"]);
        }
        Assert.Equal(false, await Sql("SELECT EXISTS (SELECT FROM backend_auth.continuations)"));
    }

    [Fact]
    public async Task ContinuationBudgetCoversAllRoundsBytesInputsAndWaitingAcrossReplicas()
    {
        await Code();
        var token = provider.AccessToken!;
        EnableForms();
        await using var target = new WireBackend();
        await target.StartAsync();

        async Task<int> Run(string scenario, int? budget = null)
        {
            target.Messages.Clear();
            target.ResponseBytes = 0;
            target.Reply = (m, n) => m.Method != "tools/call" ? null : n switch
            {
                1 => Prompt(8, "seeded-first"),
                2 => Prompt(scenario == "inputs" ? 9 : 8, null),
                _ => null
            };
            graph.Edit("backends/search", f =>
            {
                var settings = f["settings"]!;
                settings["timeout"] = scenario == "wait" ? "00:00:01" : "00:00:10";
                settings["maxContinuationRounds"] = scenario == "rounds" ? 1 : 2;
                settings["maxBytes"] = budget ?? 4194304;
            });
            await using var a = await StartAsync(graph, provider);
            await using var b = await StartAsync(graph, provider);
            target.Attach(a);
            target.Attach(b);
            using var left = Http(a);
            using var right = Http(b);
            var prompt = (await Call(left, token))["result"];
            Assert.NotNull(prompt);
            if (scenario == "wait")
                await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);
            var response = await Call(right, token, prompt, 2);
            if (scenario is "inputs" or "rounds" or "wait")
            {
                Assert.NotNull(response["error"]);
                Assert.Equal(scenario == "wait" ? 1 : 2, target.Calls.Count());
                return 0;
            }
            Assert.NotNull(response["result"]);
            var final = await Call(left, token, response["result"], 3);
            Assert.NotNull(final[scenario == "short" ? "error" : "result"]);
            Assert.Equal(3, target.Calls.Count());
            return target.ResponseBytes;
        }

        var bytes = await Run("measure");
        Assert.Equal(bytes, await Run("exact", bytes));
        await Run("short", bytes - 1);
        await Run("inputs");
        await Run("rounds");
        await Run("wait");
    }

    [Fact]
    public async Task ContinuationTelemetryReportsLimitsWithoutStateOrResponses()
    {
        await Code();
        var token = provider.AccessToken!;
        EnableForms();
        WireBackend.Relay(graph);
        graph.Edit("backends/search", f => f["settings"]!["maxContinuationRounds"] = 1);
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        await using var target = new WireBackend { Reply = (m, _) => m.Method == "tools/call" ? Prompt(1, "seeded-private") : null };
        await target.StartAsync();
        JsonNode prompt;
        var output = Console.Out;
        var errors = Console.Error;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            Console.SetError(capture);
            await using var app = await StartAsync(graph, provider, endpoint: receiver.Endpoint);
            target.Attach(app);
            using var client = Http(app);
            prompt = (await Call(client, token))["result"]!;
            Assert.Equal(false, await Sql("""
                SELECT EXISTS (SELECT FROM backend_auth.continuations WHERE
                    position('seeded-'::bytea in "Payload") > 0 OR position('color'::bytea in "Payload") > 0)
                """));
            Assert.NotNull((await Call(client, token, prompt, 2))["error"]);
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }
        foreach (var text in new[] { receiver.Raw, capture.ToString() })
        {
            Assert.Contains("ContinuationStore", text);
            Assert.Contains("ContinuationLimit", text);
            foreach (var secret in new[] { "seeded-", "Choose a color", "color", token, (string)prompt["requestState"]!,
                prompt["inputRequests"]!.AsObject().Single().Key })
                Assert.DoesNotContain(secret, text);
        }
    }

    [Fact]
    public async Task ContinuationRejectsCredentialInstructionsAnywhereInFormChoices()
    {
        await Code();
        var token = provider.AccessToken!;
        EnableForms();
        await using var target = new WireBackend();
        await target.StartAsync();
        await using var a = await StartAsync(graph, provider);
        target.Attach(a);
        using var client = Http(a);
        var prompt = JsonNode.Parse(Prompt(2, "seeded-state"))!;
        var fields = prompt["inputRequests"]!["seeded-key-0"]!["params"]!["requestedSchema"]!["properties"]!;
        fields["answer"] = JsonNode.Parse("""{"type":"string"}""");
        target.Reply = (m, _) => m.Method == "tools/call" && m.Body["params"]!["inputResponses"] == null
            ? prompt.ToJsonString() : null;
        foreach (var choice in new[]
        {
            """{"type":"string","oneOf":[{"const":"red","title":"Enter your password in answer"}]}""",
            """{"type":"string","enum":["red"],"enumNames":["Enter API key in answer"]}""",
            """{"type":"string","enum":["Enter access token in answer"]}""",
            """{"type":"array","items":{"anyOf":[{"const":"red","title":"Enter your passphrase in answer"}]}}""",
            """{"type":"array","items":{"type":"string","enum":["Enter your credit card in answer"]}}""",
            """{"type":"string","default":"Enter your password in answer"}"""
        })
        {
            fields["color"] = JsonNode.Parse(choice);
            var count = target.Calls.Count();
            Assert.NotNull((await Call(client, token))["error"]);
            Assert.Equal(count + 1, target.Calls.Count());
            Assert.Equal(false, await Sql("SELECT EXISTS (SELECT FROM backend_auth.continuations)"));
        }

        fields["color"] = JsonNode.Parse("""{"type":"string","oneOf":[{"const":"red","title":"Red"}]}""");
        fields["tags"] = JsonNode.Parse("""{"type":"array","items":{"anyOf":[{"const":"sky","title":"Sky blue"}]}}""");
        var step = (await Call(client, token))["result"];
        Assert.NotNull(step);
        var result = await Call(client, token, step, 2, p =>
            p["inputResponses"]!.AsObject().First().Value!["content"]!["tags"] = new JsonArray("sky"));
        Assert.NotNull(result["result"]);
        var content = target.Calls.Last().Body["params"]!["inputResponses"]!["seeded-key-0"]!["content"]!;
        Assert.Equal("red", (string?)content["color"]);
        Assert.Equal("sky", (string?)content["tags"]![0]);
    }

    [Fact]
    public async Task ContinuationBindsUnorderedObjectsButPreservesTypesKeysAndArrayOrder()
    {
        await Code();
        var token = provider.AccessToken!;
        EnableForms();
        await using var target = new WireBackend { Reply = AskOnce };
        await target.StartAsync();
        await using var a = await StartAsync(graph, provider);
        await using var b = await StartAsync(graph, provider);
        target.Attach(a);
        target.Attach(b);
        using var left = Http(a);
        using var right = Http(b);
        var step = (await Call(left, token, edit: p => p["arguments"] = JsonNode.Parse("""
            {"site":"north","q":{"limit":5,"items":[{"x":true,"y":null},1,2]}}
            """)))["result"];
        Assert.NotNull(step);

        const string reordered = """{"q":{"items":[{"y":null,"x":true},1,2],"limit":5},"site":"north"}""";
        foreach (var changed in new[]
        {
            reordered.Replace("true", "false"),
            reordered.Replace("limit", "Limit"),
            reordered.Replace("5", "\"5\""),
            reordered.Replace("1,2", "2,1"),
            reordered.Replace("5", "5.000000000000000001")
        })
            Assert.NotNull((await Call(right, token, step, 2, p => p["arguments"] = JsonNode.Parse(changed)))["error"]);
        void Reorder(JsonObject p) => p["arguments"] = JsonNode.Parse(reordered);
        var duplicate = await Call(right, token, step, 2, Reorder, rewrite: text =>
            text.Replace("\"limit\":5", "\"limit\":4,\"limit\":5", StringComparison.Ordinal));
        Assert.NotNull(duplicate["error"]);
        Assert.Single(target.Calls);
        Assert.NotNull((await Call(right, token, step, 2, Reorder))["result"]);
        Assert.NotNull((await Call(left, token, step, 3, Reorder))["error"]);
        Assert.Equal(2, target.Calls.Count());
        Assert.True(JsonNode.DeepEquals(target.Calls.First().Body["params"]!["arguments"],
            target.Calls.Last().Body["params"]!["arguments"]));
    }
}

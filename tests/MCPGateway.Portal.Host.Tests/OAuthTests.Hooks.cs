using System.Text.Json.Nodes;
using MCPGateway.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HooksExcludeConsentTokenExchangeRefreshAndFormDataFromTrafficAndTelemetry(bool fail)
    {
        BackendGraph();
        HookFixture.Enable(graph);
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        var clock = new RefreshClock();
        using var oauth = new IndependentProvider { Lifetime = 60, Refresh = _ => Task.FromResult(Refreshed()) };
        const string answer = "IndigoAnswerMarker";
        const string diagnostic = "raw-hook-diagnostic-marker";
        await using var target = new WireBackend(https: true)
        {
            // Use an open string field so the answer is absent from the prompt.
            Reply = (m, n) => AskOnce(m, n)?.Replace(""","enum":["red","blue"]""", "", StringComparison.Ordinal),
            Intercept = async (m, http, n) =>
            {
                if (!fail || n != 2 || m.Path != HookFixture.After)
                    return false;
                await http.Response.WriteAsync(diagnostic, http.RequestAborted);
                return true;
            }
        };
        await target.StartAsync();
        string reference;
        string handle;
        var output = Console.Out;
        var errors = Console.Error;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            Console.SetError(capture);
            await using var app = await StartAsync(graph, provider, time: clock, endpoint: receiver.Endpoint);
            target.Attach(app);
            oauth.Attach(app);
            using var http = Http(app);
            var callback = await Connect(http, http, oauth);
            using var accepted = await Send(http, callback.Path, callback.Cookies);
            using var result = await Receipt(http, accepted, callback.Cookies);
            reference = await CompleteLogin(http, result, callback.Cookies);
            clock.Advance(61);
            Assert.Single((await WireBackend.SendAsync(http, reference))["result"]!["tools"]!.AsArray());
            Assert.Equal(FirstRefresh, Assert.Single(oauth.Submitted));
            Assert.Empty(target.Hooks);
            var prompt = (await Call(http, reference))["result"]!;
            handle = (string)prompt["requestState"]!;
            Assert.DoesNotContain(answer, prompt.ToJsonString());
            var reply = await Call(http, reference, prompt, 2,
                edit: p => p["inputResponses"]!.AsObject().Single().Value!["content"]!["color"] = answer);
            if (fail)
                HookFixture.Error(reply, false, false, 2);
            else
                Assert.NotNull(reply["result"]);
            Assert.DoesNotContain(answer, reply.ToJsonString());
            Assert.DoesNotContain(diagnostic, reply.ToJsonString());
            Assert.Equal(2, target.Calls.Count());
            var resumed = Assert.Single(target.Messages, m => m.Body.ToJsonString().Contains(answer, StringComparison.Ordinal));
            Assert.Same(target.Calls.Last(), resumed);
            Assert.Equal(answer, (string?)resumed.Body["params"]!["inputResponses"]!["seeded-key-0"]!["content"]!["color"]);
            Assert.All(target.Messages, m => Assert.DoesNotContain(diagnostic, m.Body.ToJsonString()));
            Assert.Equal(4, target.Hooks.Count());
            var hooks = new Queue<WireBackend.Message>(target.Hooks);
            foreach (var call in target.Calls)
            {
                Assert.Equal("Bearer " + NextBearer, call.Headers["Authorization"]);
                HookFixture.Check(hooks.Dequeue(), call, null, "cloudflare-mcp");
                HookFixture.Check(hooks.Dequeue(), call, call == target.Calls.First() ? HookFixture.Pending : HookFixture.Success, "cloudflare-mcp");
            }
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }
        HookFixture.Signals(receiver, "BeforeHook", "Success");
        HookFixture.Signals(receiver, "AfterHook", fail ? ["Success", "Error"] : ["Success"]);
        foreach (var text in new[] { receiver.Raw, capture.ToString() })
        {
            Assert.Contains("AfterHook", text);
            foreach (var marker in new[] { "seeded-", "Choose a color", "found one", reference, handle, NextBearer, answer, diagnostic })
                Assert.DoesNotContain(marker, text);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HooksGateCrossReplicaFormAndStateContinuations(bool before, bool after)
    {
        var token = await Redeem(first, await Code());
        EnableForms();
        HookFixture.Enable(graph, before, after);
        await using var target = new WireBackend(https: true);
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        target.Attach(left);
        target.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        foreach (var legacy in new[] { false, true })
        {
            target.Legacy = legacy;
            foreach (var stream in new[] { false, true })
            {
                target.EventStream = stream;
                target.Messages.Clear();
                var result = await WireBackend.SendAsync(a, token, "find__search", legacy: legacy);
                Assert.NotNull(result["result"]);
                var call = Assert.Single(target.Calls);
                Assert.Equal((before ? 1 : 0) + (after ? 1 : 0), target.Hooks.Count());
                foreach (var hook in target.Hooks)
                    HookFixture.Check(hook, call, hook.Path == HookFixture.After ? HookFixture.Success : null, "cloudflare-mcp");
            }
        }
        target.Legacy = false;
        target.Reply = (m, n) => m.Method != "tools/call" ? null : n switch
        {
            1 => Prompt(1, "seeded-state"),
            2 => """{"resultType":"input_required","requestState":"seeded-next"}""",
            _ => null
        };
        target.Messages.Clear();
        var prompt = (await Call(a, token))["result"]!;
        Assert.Equal("input_required", (string?)prompt["resultType"]);
        Assert.NotNull((await Call(b, token, prompt, 2))["result"]);
        var calls = target.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(3, calls.Select(c => c.Body["id"]!.ToString()).Distinct().Count());
        Assert.Contains("red", calls[1].Body.ToJsonString());
        Assert.Contains("seeded-next", calls[2].Body.ToJsonString());
        var hooks = new Queue<WireBackend.Message>(target.Hooks);
        foreach (var call in calls)
        {
            if (before)
                HookFixture.Check(hooks.Dequeue(), call, null, "cloudflare-mcp");
            if (after)
                HookFixture.Check(hooks.Dequeue(), call, call == calls.Last() ? HookFixture.Success : HookFixture.Pending, "cloudflare-mcp");
        }
        Assert.Empty(hooks);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task HookDenialStopsBeforeInputAndConsumesAnyExistingHandle(int blockAt, bool before)
    {
        var token = await Redeem(first, await Code());
        EnableForms();
        HookFixture.Enable(graph);
        await using var target = new WireBackend(https: true)
        {
            Reply = (m, n) => m.Method == "tools/call" ? n == 1 ? Prompt(1, "seeded-state") :
                """{"resultType":"input_required","requestState":"seeded-next"}""" : null,
            Intercept = async (m, http, n) =>
            {
                if (before ? m.Path != HookFixture.Before || n + 1 != blockAt : m.Path != HookFixture.After || n != blockAt)
                    return false;
                await http.Response.WriteAsync(HookFixture.Deny, http.RequestAborted);
                return true;
            }
        };
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        await using var right = await StartAsync(graph, provider);
        target.Attach(left);
        target.Attach(right);
        using var a = Http(left);
        using var b = Http(right);
        var firstStep = await Call(a, token);
        if (blockAt == 1)
            HookFixture.Error(firstStep, before, true, 1);
        else
        {
            var prompt = firstStep["result"]!;
            HookFixture.Error(await Call(b, token, prompt, 2), before, true, 2);
            var count = target.Messages.Count;
            Assert.NotNull((await Call(a, token, prompt, 3))["error"]);
            Assert.Equal(count, target.Messages.Count);
        }
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.continuations"));
        Assert.Equal(blockAt - (before ? 1 : 0), target.Calls.Count());
        Assert.Equal(2 * blockAt - (before ? 1 : 0), target.Hooks.Count());
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("withdraw")]
    [InlineData("revoke")]
    public async Task HookWaitRechecksAuthorityOnTheOtherReplica(string action)
    {
        var token = await Redeem(first, await Code());
        BackendGraph();
        HookFixture.Enable(graph);
        var clock = new RefreshClock();
        await using var left = await StartAsync(graph, provider, time: clock);
        await using var right = await StartAsync(graph, provider, time: clock);
        using var a = Http(left);
        using var b = Http(right);
        await Replace(SearchGrant(left));
        var grant = SearchGrant(right);
        var current = (await grant.ReadAsync(Ct))!;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new WireBackend(https: true)
        {
            Intercept = async (m, http, _) =>
            {
                if (m.Path == HookFixture.Before)
                {
                    ready.SetResult();
                    await resume.Task.WaitAsync(http.RequestAborted);
                }
                return false;
            }
        };
        await target.StartAsync();
        target.Attach(left);
        var pending = Call(a, token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        if (action == "withdraw")
            Assert.True(await grant.WithdrawAsync(current.Generation, Ct));
        else if (action == "revoke")
            (await Revoke(b, token)).EnsureSuccessStatusCode().Dispose();
        else
            clock.Advance(601);
        resume.SetResult();
        Assert.NotNull((await pending)["error"]);
        Assert.Empty(target.Calls);
        Assert.Single(target.Hooks);
    }

    [Fact]
    public async Task HookPublicationRetiresOldConsentAndStateButKeepsIndependentNamedGrants()
    {
        var token = await Redeem(first, await Code());
        BackendGraph();
        MapSearch("""["search",{"backend":"search","connection":"archive","prefix":"archive"}]""");
        HookFixture.Enable(graph);
        await using var target = new WireBackend(https: true) { Reply = AskOnce };
        await target.StartAsync();
        await using var left = await StartAsync(graph, provider);
        using var a = Http(left);
        target.Attach(left);
        var primary = SearchGrant(left);
        var alternate = left.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "search", SearchCaller(), "archive");
        await Replace(primary);
        await Replace(alternate);
        var generation = (await primary.ReadAsync(Ct))!.Generation;
        var archive = (await alternate.ReadAsync(Ct))!.Generation;
        var prompt = (await Call(a, token))["result"]!;
        Assert.NotNull((await Call(a, token, name: "archive__search"))["result"]);
        Assert.Equal(2, target.Calls.Count());
        Assert.Equal(4, target.Hooks.Count());
        Assert.DoesNotContain("archive", string.Join("", target.Hooks.Select(h => h.Body.ToJsonString())));
        graph.Edit("backends/search", b => b["hooks"]!["after"] = "https://new.example.org/release");
        await using var right = await StartAsync(graph, provider);
        using var b = Http(right);
        target.Attach(right);
        var grant = await SearchGrant(right).ReadAsync(Ct);
        Assert.Equal(generation, grant!.Generation);
        Assert.False(grant.Approved);
        var other = right.Services.GetRequiredService<IGrantStore>().Open("cloudflare-mcp", "search", SearchCaller(), "archive");
        Assert.Equal(archive, (await other.ReadAsync(Ct))!.Generation);
        Assert.False((await other.ReadAsync(Ct))!.Approved);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM backend_auth.continuations"));
        target.Messages.Clear();
        Assert.NotNull((await Call(b, token))["error"]);
        Assert.NotNull((await Call(b, token, prompt, 2))["error"]);
        Assert.Empty(target.Messages);
    }
}

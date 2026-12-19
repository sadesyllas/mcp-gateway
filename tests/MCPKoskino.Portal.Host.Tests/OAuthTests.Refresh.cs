using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using MCPKoskino.Backends;
using MCPKoskino.Connections;
using MCPKoskino.Core;
using MCPKoskino.Grants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    private sealed class RefreshClock : TimeProvider
    {
        private long ticks = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5).UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        internal void Advance(int seconds) => Interlocked.Add(ref ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    private const string FirstRefresh = "seeded-independent-refresh";
    private const string Rotated = "seeded-next-refresh";
    private const string NextBearer = "seeded-private:opaque/signed+==";

    private static HttpResponseMessage Refreshed(string access = NextBearer, string? refresh = Rotated,
        string? scope = null, int lifetime = 60)
    {
        var result = new JsonObject { ["access_token"] = access, ["expires_in"] = lifetime, ["token_type"] = "Bearer" };
        if (refresh != null)
            result.Add("refresh_token", refresh);
        if (scope != null)
            result.Add("scope", scope);
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
    }

    private static HttpResponseMessage Rejection(HttpStatusCode status, string error) =>
        new(status) { Content = JsonContent.Create(new { error, error_description = "seeded-private-detail" }) };

    private sealed class RefreshPair(OAuthTests test) : IAsyncDisposable
    {
        internal readonly RefreshClock Clock = new();
        internal readonly IndependentProvider Provider = new() { Lifetime = 60 };
        internal readonly WireBackend Target = new();
        internal WebApplication Left = null!, Right = null!;
        internal HttpClient A = null!, B = null!;
        internal string Reference = null!;
        internal string Session = null!;
        internal IBackendGrant Grant => test.SearchGrant(Right);
        internal GrantSnapshot Original = null!;
        internal DateTimeOffset Now => Clock.GetUtcNow();

        internal async Task StartAsync(string endpoint = "", int timeout = 120, bool shorterStorage = true, Action<int>? configure = null)
        {
            test.BackendGraph();
            test.graph.Edit("backends/search", b =>
            {
                if (shorterStorage)
                    b["settings"]!["storageTtl"] = "00:05:00";
                b["settings"]!["maxSessionTime"] = "00:06:00";
                b["settings"]!["timeout"] = TimeSpan.FromSeconds(timeout).ToString();
            });
            await Target.StartAsync();
            configure?.Invoke(1);
            Left = await OAuthTests.StartAsync(test.graph, test.provider, endpoint: endpoint, time: Clock);
            configure?.Invoke(2);
            Right = await OAuthTests.StartAsync(test.graph, test.provider, endpoint: endpoint, time: Clock);
            foreach (var app in new[] { Left, Right })
            {
                Provider.Attach(app);
                Target.Attach(app);
            }
            A = Http(Left);
            B = Http(Right);
            var callback = await test.Connect(A, B, Provider);
            using var accepted = await Send(B, callback.Path, callback.Cookies);
            using var result = await Receipt(A, accepted, callback.Cookies);
            Reference = await CompleteLogin(B, result, callback.Cookies, session: cookie => Session = cookie);
            Original = (await Grant.ReadAsync(Ct))!;
            Assert.Equal(Original.AuthorizedAt.AddMinutes(6), Original.Deadline);
        }

        internal void StallUntil(TaskCompletionSource release, bool invalid = false)
        {
            Provider.Refresh = async ct =>
            {
                Entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return invalid ? Rejection(HttpStatusCode.BadRequest, "invalid_grant") : Refreshed();
            };
        }

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            A?.Dispose();
            B?.Dispose();
            if (Left != null)
                await Left.DisposeAsync();
            if (Right != null)
                await Right.DisposeAsync();
            await Target.DisposeAsync();
            Provider.Dispose();
        }
    }

    [Fact]
    public async Task RefreshOneOwnerRotatesAndWaitersReadTheWinningVersionOnBothReplicas()
    {
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        await using (var pair = new RefreshPair(this))
        {
            await pair.StartAsync(receiver.Endpoint);
            pair.Clock.Advance(53);
            Assert.Single((await WireBackend.SendAsync(pair.A, pair.Reference))["result"]!["tools"]!.AsArray());
            Assert.Empty(pair.Provider.Submitted);
            pair.Target.Messages.Clear();
            pair.Clock.Advance(2);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pair.StallUntil(release);
            var owner = Call(pair.A, pair.Reference);
            await pair.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
            var waiters = Enumerable.Range(0, 4).Select(_ => Call(pair.B, pair.Reference)).ToArray();
            Assert.True((await pair.Grant.ReadAsync(Ct))!.RefreshPending);
            Assert.Equal(pair.Original.StoredUntil, (await pair.Grant.ReadAsync(Ct))!.StoredUntil);
            await Task.Delay(250, Ct);
            Assert.Empty(pair.Target.Messages);
            release.SetResult();
            var results = await Task.WhenAll(waiters.Append(owner));
            Assert.All(results, result => Assert.NotNull(result["result"]));
            Assert.Equal(5, pair.Target.Calls.Count());
            Assert.All(pair.Target.Messages, m => Assert.Equal("Bearer " + NextBearer, m.Headers["Authorization"]));
            Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
            var winner = (await pair.Grant.ReadAsync(Ct))!;
            Assert.Equal(pair.Original.Generation, winner.Generation);
            Assert.NotEqual(pair.Original.Version, winner.Version);
            Assert.Equal(pair.Original.Deadline, winner.Deadline);
            Assert.Equal(pair.Original.AuthorizedAt, winner.AuthorizedAt);
            Assert.Equal(Rotated, winner.Refresh(pair.Now));
            Assert.Equal(pair.Original.StoredUntil.AddSeconds(55), winner.StoredUntil);
            pair.Clock.Advance(60);
            const string jwt = "eyJhbGciOiJSUzI1NiJ9.eyJ2ZXIiOiIyLjAifQ.seeded-signature";
            pair.Provider.Refresh = _ => Task.FromResult(Refreshed(jwt, null, "issues.read"));
            Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
            Assert.Equal("Bearer " + jwt, pair.Target.Calls.Last().Headers["Authorization"]);
            Assert.Equal([FirstRefresh, Rotated], pair.Provider.Submitted.ToArray());
            Assert.Equal(1, pair.Provider.Registrations);
            var retained = (await pair.Grant.ReadAsync(Ct))!;
            Assert.Equal(Rotated, retained.Refresh(pair.Now));
            Assert.Equal(pair.Original.Deadline, retained.StoredUntil);
            pair.Clock.Advance(245);
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            AssertReconnect(await Call(pair.A, pair.Reference));
            Assert.Equal(2, pair.Provider.Submitted.Count);
        }
        Assert.Contains("LeaseContention", receiver.Raw);
        Assert.Contains("Refresh", receiver.Raw);
        Assert.Contains("Reconnect", receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
    }

    private static void AssertReconnect(JsonNode response) =>
        Assert.Contains("Reconnect", (string?)response["error"]!["message"]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshAcrossFormContinuationNeverReplaysAndWithheldRefreshRequiresReconnect(bool granted)
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.IssueRefresh = granted;
        await pair.StartAsync();
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        pair.Target.Reply = AskOnce;
        var step = (await Call(pair.A, pair.Reference))["result"];
        Assert.NotNull(step);
        pair.Clock.Advance(61);
        var resumed = await Call(pair.B, pair.Reference, step, 2);
        if (granted)
        {
            Assert.NotNull(resumed["result"]);
            Assert.Equal(2, pair.Target.Calls.Count());
            Assert.Equal("Bearer " + NextBearer, pair.Target.Calls.Last().Headers["Authorization"]);
            Assert.Equal("seeded-state", (string?)pair.Target.Calls.Last().Body["params"]!["requestState"]);
            Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
        }
        else
        {
            AssertReconnect(resumed);
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            var results = await Task.WhenAll(Call(pair.A, pair.Reference), Call(pair.B, pair.Reference));
            Assert.All(results, AssertReconnect);
            Assert.Single(pair.Target.Calls);
            Assert.Empty(pair.Provider.Submitted);
            Assert.Equal("Tool unavailable.", (string?)(await Call(pair.A, pair.Reference, name: "find__unknown"))["error"]!["message"]);
        }
        Assert.NotNull((await Call(pair.A, pair.Reference, step, 3))["error"]);
        Assert.Equal(granted ? 2 : 1, pair.Target.Calls.Count());
    }

    [Theory]
    [InlineData("invalid_grant", 400)]
    [InlineData("invalid_grant", 403)]
    [InlineData("invalid_grant", 429)]
    [InlineData("contradiction", 403)]
    [InlineData("contradiction", 429)]
    [InlineData("lost")]
    [InlineData("reset")]
    [InlineData("malformed")]
    [InlineData("expansion")]
    [InlineData("expiry")]
    [InlineData("server")]
    public async Task RefreshUncertainOrInvalidCannotBeRepeatedByAnotherReplica(string fault, int status = 400)
    {
        await using var receiver = new OtlpReceiver();
        await receiver.StartAsync();
        await using (var pair = new RefreshPair(this))
        {
            await pair.StartAsync(receiver.Endpoint);
            pair.Clock.Advance(61);
            pair.Provider.Refresh = _ => Task.FromResult(fault switch
            {
                "lost" => throw new HttpRequestException("seeded-lost-response"),
                "reset" => throw new HttpRequestException(HttpRequestError.ConnectionError,
                    "seeded-connection-reset", new SocketException((int)SocketError.ConnectionReset)),
                "malformed" => Refreshed("seeded-bad,token"),
                "expansion" => Refreshed(scope: "issues.read issues.write"),
                "expiry" => Refreshed(lifetime: 0),
                "server" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                "contradiction" => new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = JsonContent.Create(new { access_token = NextBearer, refresh_token = Rotated, expires_in = 60, token_type = "Bearer" })
                },
                _ => Rejection((HttpStatusCode)status, "invalid_grant")
            });
            AssertReconnect(await Call(pair.A, pair.Reference));
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            AssertReconnect(await Call(pair.B, pair.Reference));
            Assert.Empty((await WireBackend.SendAsync(pair.A, pair.Reference))["result"]!["tools"]!.AsArray());
            Assert.Single(pair.Provider.Submitted);
            Assert.Empty(pair.Target.Messages);
        }
        Assert.Contains(fault == "invalid_grant" ? "InvalidGrant" : "Uncertain", receiver.Raw);
        Assert.DoesNotContain("seeded-", receiver.Raw);
    }

    [Theory]
    [InlineData(403, true)]
    [InlineData(429, true)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task RefreshClearFailurePreservesDeadlinesAndDoesNotTriggerFallback(int status, bool empty = false)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(55);
        if (status == 0)
            pair.Provider.Fault = "issuer";
        pair.Provider.Refresh = _ => Task.FromResult(empty ? new HttpResponseMessage((HttpStatusCode)status) :
            Rejection((HttpStatusCode)status, "temporarily_unavailable"));
        var result = await WireBackend.SendAsync(pair.A, pair.Reference);
        Assert.Contains("temporarily unavailable", (string?)result["error"]!["message"]);
        Assert.Empty(pair.Target.Messages);
        Assert.Equal(status == 0 ? 0 : 1, pair.Provider.Submitted.Count);
        var retained = (await pair.Grant.ReadAsync(Ct))!;
        Assert.False(retained.RefreshPending);
        Assert.Equal(pair.Original.Version, retained.Version);
        Assert.Equal(pair.Original.Deadline, retained.Deadline);
        Assert.Equal(pair.Original.StoredUntil, retained.StoredUntil);
        Assert.Equal(FirstRefresh, retained.Refresh(pair.Now));
        pair.Provider.Fault = null;
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
        Assert.Single(pair.Target.Calls);
        Assert.Equal(status == 0 ? 1 : 2, pair.Provider.Submitted.Count);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(401)]
    public async Task RefreshNeverReplaysARefusedToolAndOnlyRetiresInvalidToken(int status)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        pair.Target.Intercept = (m, context, count) =>
        {
            if (m.Method != "tools/call" || count != 1)
                return Task.FromResult(false);
            context.Response.StatusCode = status;
            context.Response.Headers.WWWAuthenticate = "Bearer realm=\"seeded-realm\", error=\"invalid_token\"";
            return Task.FromResult(true);
        };
        Assert.NotNull((await Call(pair.A, pair.Reference))["error"]);
        Assert.Single(pair.Target.Calls);
        Assert.Empty(pair.Provider.Submitted);
        var retained = (await pair.Grant.ReadAsync(Ct))!;
        Assert.Equal(status == 403 ? pair.Provider.Access : null, retained.Access(pair.Now));
        Assert.Equal(pair.Original.StoredUntil, retained.StoredUntil);
        Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
        Assert.Equal(2, pair.Target.Calls.Count());
        Assert.Equal(status == 403 ? 0 : 1, pair.Provider.Submitted.Count);
        Assert.Equal("Bearer " + (status == 403 ? pair.Provider.Access : NextBearer),
            pair.Target.Calls.Last().Headers["Authorization"]);
    }

    [Theory]
    [InlineData("disconnect", false)]
    [InlineData("replace", false)]
    [InlineData("replace", true)]
    [InlineData("lease", false)]
    [InlineData("lease", true)]
    [InlineData("storage", false)]
    [InlineData("session", false)]
    [InlineData("takeover", false)]
    [InlineData("database", false)]
    public async Task RefreshStalledOwnerCannotBlockWritesOrApplyAStaleOutcome(string race, bool invalid)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync(shorterStorage: race != "session");
        pair.Clock.Advance(61);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.StallUntil(release, invalid);
        var owner = Call(pair.A, pair.Reference);
        await pair.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        var other = pair.Right.Services.GetRequiredService<IGrantStore>().Open("atlassian-mcp", "search", grantCaller);
        await Replace(other).WaitAsync(TimeSpan.FromSeconds(2), Ct);
        var grant = pair.Grant;
        Assert.True((await grant.ReadAsync(Ct))!.RefreshPending);
        switch (race)
        {
            case "replace":
                await Replace(grant).WaitAsync(TimeSpan.FromSeconds(2), Ct);
                break;
            case "disconnect":
                Assert.True(await grant.RemoveAsync(pair.Original.Generation, Ct).WaitAsync(TimeSpan.FromSeconds(2), Ct));
                break;
            case "database":
                await DisableDatabaseAsync();
                break;
            case "session":
                pair.Clock.Advance(299);
                break;
            case "storage":
                pair.Clock.Advance(239);
                break;
            default:
                pair.Clock.Advance(31);
                if (race == "takeover")
                    AssertReconnect(await Call(pair.B, pair.Reference));
                break;
        }
        release.SetResult();
        Assert.NotNull((await owner)["error"]);
        if (race == "database")
        {
            await database.AllowConnectionsAsync(db.Database, true, Ct);
            pair.Clock.Advance(31);
        }
        if (race is "lease" or "database")
        {
            var stalled = (await grant.ReadAsync(Ct))!;
            Assert.Equal(pair.Original.Version, stalled.Version);
            Assert.Equal(pair.Original.StoredUntil, stalled.StoredUntil);
            AssertReconnect(await Call(pair.B, pair.Reference));
        }
        var final = await grant.ReadAsync(Ct);
        if (race == "replace")
        {
            Assert.NotNull(final);
            Assert.NotEqual(pair.Original.Generation, final.Generation);
            Assert.Equal("seeded-same-token", final.Access(pair.Now));
        }
        else
            Assert.Null(final);
        Assert.Single(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshAfterCrashOnlyReusesProvablyUnsentToken(bool dispatched)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(61);
        var lease = await pair.Grant.TryLeaseAsync(pair.Original.Version, TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(lease);
        if (dispatched)
            Assert.True(await lease.StartExchangeAsync(Ct));
        pair.Clock.Advance(30);
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        var result = await Call(pair.A, pair.Reference);
        if (dispatched)
        {
            AssertReconnect(result);
            Assert.Empty(pair.Provider.Submitted);
            Assert.Null(await pair.Grant.ReadAsync(Ct));
        }
        else
        {
            Assert.NotNull(result["result"]);
            Assert.Single(pair.Provider.Submitted);
            Assert.Equal(pair.Original.Deadline, (await pair.Grant.ReadAsync(Ct))!.Deadline);
        }
        Assert.Equal(dispatched ? 0 : 1, pair.Target.Calls.Count());
        Assert.False(await lease.RevokeAsync(Ct));
    }

    [Fact]
    public async Task RefreshDispatchTimeoutLeavesADurableFenceAndDoesNotReplayOnTakeover()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync(timeout: 1);
        pair.Clock.Advance(61);
        pair.StallUntil(new());
        var result = await Call(pair.A, pair.Reference);
        Assert.NotNull(result["error"]);
        Assert.True(pair.Entered.Task.IsCompletedSuccessfully);
        Assert.True((await pair.Grant.ReadAsync(Ct))!.RefreshPending);
        pair.Clock.Advance(31);
        AssertReconnect(await Call(pair.B, pair.Reference));
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        Assert.Single(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
    }

    [Fact]
    public async Task RefreshSkipsUnapprovedClientsAndNeverCreatesAnotherDynamicRegistration()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(61);
        var other = await Consent(pair.A, pair.B, Document);
        using var skipped = await Choose(pair.A, other, "skip");
        var otherToken = await CompleteLogin(pair.B, skipped, other.Cookies, Document);
        Assert.NotNull((await Call(pair.B, otherToken))["error"]);
        Assert.Empty(pair.Provider.Submitted);
        await Sql("DELETE FROM backend_auth.registrations");
        var list = await WireBackend.SendAsync(pair.A, pair.Reference);
        Assert.Contains("temporarily unavailable", (string?)list["error"]!["message"]);
        Assert.Equal(1, pair.Provider.Registrations);
        Assert.Empty(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
        Assert.Equal(pair.Original.StoredUntil, (await pair.Grant.ReadAsync(Ct))!.StoredUntil);
    }

    [Fact]
    public async Task RefreshBetweenDiscoveryAndDispatchRechecksRevokedPortalSession()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Target.Intercept = (message, _, _) =>
        {
            if (message.Method == "tools/list")
                pair.Clock.Advance(61);
            return Task.FromResult(false);
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.StallUntil(release);
        var call = Call(pair.A, pair.Reference);
        await pair.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        using var revoked = await Revoke(pair.B, pair.Reference);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        release.SetResult();
        Assert.NotNull((await call)["error"]);
        Assert.Empty(pair.Target.Calls);
        Assert.Single(pair.Provider.Submitted);
        Assert.Equal(Rotated, (await pair.Grant.ReadAsync(Ct))!.Refresh(pair.Now));
    }

    [Fact]
    public async Task RefreshChecksLeaseAfterMetadataBeforeAnySensitivePost()
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(61);
        pair.Provider.OnMetadata = _ =>
        {
            pair.Clock.Advance(31);
            return Task.CompletedTask;
        };
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        Assert.NotNull((await Call(pair.A, pair.Reference))["error"]);
        Assert.Empty(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
        var expired = (await pair.Grant.ReadAsync(Ct))!;
        Assert.True(expired.LeaseExpired);
        Assert.Equal(pair.Original.StoredUntil, expired.StoredUntil);
        pair.Provider.OnMetadata = null;
        Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
        Assert.Single(pair.Provider.Submitted);
        Assert.Single(pair.Target.Calls);
    }

    [Fact]
    public async Task RefreshNonrefreshableBearerRejectionRevokesWithoutRetryingTheTool()
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.IssueRefresh = false;
        await pair.StartAsync();
        pair.Target.Intercept = (m, context, _) =>
        {
            if (m.Method != "tools/call")
                return Task.FromResult(false);
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Bearer error=invalid_token";
            return Task.FromResult(true);
        };
        AssertReconnect(await Call(pair.A, pair.Reference));
        Assert.Null(await pair.Grant.ReadAsync(Ct));
        AssertReconnect(await Call(pair.B, pair.Reference));
        Assert.Single(pair.Target.Calls);
        Assert.Empty(pair.Provider.Submitted);
    }

    private sealed class RefreshEndpoint : IAsyncDisposable
    {
        private readonly WebApplication server;
        private HttpMessageInvoker? transport;
        internal readonly ConcurrentQueue<(string? Type, long? Length, string Body)> Received = new();
        internal bool LoseReply { get; init; }
        internal Func<CancellationToken, Task>? BeforeConnect { get; init; }
        internal int Attempts;

        internal RefreshEndpoint()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            server = builder.Build();
            server.Urls.Add("http://127.0.0.1:0");
            server.MapPost("/token", async (HttpContext http) =>
            {
                using var reader = new StreamReader(http.Request.Body);
                Received.Enqueue((http.Request.ContentType, http.Request.ContentLength,
                    await reader.ReadToEndAsync(http.RequestAborted)));
                if (LoseReply)
                {
                    http.Abort();
                    return;
                }
                using var reply = Refreshed();
                http.Response.ContentType = "application/json";
                await reply.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
            });
        }

        internal async Task AttachAsync(RefreshPair pair)
        {
            await server.StartAsync(Ct);
            var address = new Uri(Assert.Single(server.Urls));
            transport = new HttpMessageInvoker(new WireBackend.Loopback(address)
            {
                InnerHandler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    ConnectCallback = async (_, ct) =>
                    {
                        Interlocked.Increment(ref Attempts);
                        if (BeforeConnect != null)
                            await BeforeConnect(ct);
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync(IPAddress.Loopback, address.Port, ct);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    }
                }
            });
            pair.Provider.TokenTransport = transport;
        }

        public async ValueTask DisposeAsync()
        {
            transport?.Dispose();
            await server.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshFormReachesTheTokenEndpointOnceEvenIfItsReplyIsLost(bool loseReply)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(61);
        await using var endpoint = new RefreshEndpoint { LoseReply = loseReply };
        await endpoint.AttachAsync(pair);

        var first = await Call(pair.A, pair.Reference);
        if (loseReply)
        {
            AssertReconnect(first);
            AssertReconnect(await Call(pair.B, pair.Reference));
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            Assert.Empty(pair.Target.Messages);
        }
        else
        {
            Assert.NotNull(first["result"]);
            Assert.Equal(Rotated, (await pair.Grant.ReadAsync(Ct))!.Refresh(pair.Now));
            Assert.Equal("Bearer " + NextBearer, Assert.Single(pair.Target.Calls).Headers["Authorization"]);
        }
        var request = Assert.Single(endpoint.Received);
        Assert.Equal("application/x-www-form-urlencoded", request.Type);
        Assert.Equal(request.Body.Length, request.Length);
        var fields = QueryHelpers.ParseQuery(request.Body);
        Assert.Equal(4, fields.Count);
        Assert.Equal("refresh_token", fields["grant_type"].ToString());
        Assert.Equal(BackendResource, fields["resource"].ToString());
        Assert.Equal(FirstRefresh, fields["refresh_token"].ToString());
        Assert.Equal("controlled-client", fields["client_id"].ToString());
    }

    [Theory]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.ConnectionRefused)]
    [InlineData(SocketError.NoData)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(null)]
    public async Task RefreshTokenEndpointConnectFailurePreservesTheGrantUntilNextDemand(SocketError? error)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(55);
        var attempts = 0;
        using var transport = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (_, _) =>
            {
                Interlocked.Increment(ref attempts);
                if (error is { } failure)
                    throw new SocketException((int)failure);
                // End the TLS handshake before the transport can write the HTTP form.
                return ValueTask.FromResult<Stream>(new MemoryStream());
            }
        });
        pair.Provider.TokenTransport = transport;
        var response = await WireBackend.SendAsync(pair.A, pair.Reference);
        Assert.Equal(1, attempts);
        Assert.Empty(pair.Provider.Submitted);
        Assert.Empty(pair.Target.Messages);
        Assert.NotNull(response["error"]);
        Assert.Contains("temporarily unavailable", (string?)response["error"]!["message"]);
        var retained = await pair.Grant.ReadAsync(Ct);
        Assert.NotNull(retained);
        Assert.True(retained.Approved);
        Assert.False(retained.RefreshPending);
        Assert.Equal(pair.Original.Generation, retained.Generation);
        Assert.Equal(pair.Original.Version, retained.Version);
        Assert.Equal(pair.Original.Deadline, retained.Deadline);
        Assert.Equal(pair.Original.StoredUntil, retained.StoredUntil);
        Assert.Equal(pair.Original.AccessExpiresAt, retained.AccessExpiresAt);
        Assert.Equal(FirstRefresh, retained.Refresh(pair.Now));
        Assert.False((await SearchGrant(pair.Right, Document).ReadAsync(Ct))!.Approved);

        pair.Provider.TokenTransport = null;
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
        Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
        Assert.Equal("Bearer " + NextBearer, Assert.Single(pair.Target.Calls).Headers["Authorization"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshStaleOwnerReadsSameGenerationWinnerWithoutAnotherExchange(bool stillRefreshing)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(61);
        var metadata = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Provider.OnMetadata = async ct =>
        {
            pair.Provider.OnMetadata = null;
            metadata.SetResult();
            await resume.Task.WaitAsync(ct);
        };
        var firstOwner = Call(pair.A, pair.Reference);
        await metadata.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        pair.Clock.Advance(31);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.StallUntil(finish);
        var winner = Call(pair.B, pair.Reference);
        await pair.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
        if (stillRefreshing)
        {
            resume.SetResult();
            await Task.Delay(150, Ct);
            Assert.False(firstOwner.IsCompleted);
            Assert.Empty(pair.Target.Messages);
        }
        finish.SetResult();
        Assert.NotNull((await winner)["result"]);
        resume.TrySetResult();
        Assert.NotNull((await firstOwner)["result"]);
        Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
        Assert.Equal(2, pair.Target.Calls.Count());
        Assert.All(pair.Target.Messages, m => Assert.Equal("Bearer " + NextBearer, m.Headers["Authorization"]));
        var final = (await pair.Grant.ReadAsync(Ct))!;
        Assert.Equal(pair.Original.Generation, final.Generation);
        Assert.NotEqual(pair.Original.Version, final.Version);
        Assert.Equal(pair.Original.Deadline, final.StoredUntil);
        Assert.Equal(Rotated, final.Refresh(pair.Now));
    }

    [Fact]
    public async Task RefreshConnectionTimeoutNeverMarksAnUnsentTokenAsRotated()
    {
        await using var pair = new RefreshPair(this);
        pair.Provider.Lifetime = 350;
        await pair.StartAsync(timeout: 2, shorterStorage: false);
        pair.Clock.Advance(315);
        await using var endpoint = new RefreshEndpoint { BeforeConnect = ct => Task.Delay(Timeout.Infinite, ct) };
        await endpoint.AttachAsync(pair);
        var list = await WireBackend.SendAsync(pair.A, pair.Reference);
        Assert.NotNull(list["error"]);
        Assert.Equal(1, endpoint.Attempts);
        Assert.Empty(endpoint.Received);
        Assert.Empty(pair.Target.Messages);
        var retained = (await pair.Grant.ReadAsync(Ct))!;
        Assert.True(retained.Approved);
        Assert.Equal(pair.Original.Version, retained.Version);
        Assert.Equal(pair.Original.AccessExpiresAt, retained.AccessExpiresAt);
        Assert.Equal(pair.Original.StoredUntil, retained.StoredUntil);
        Assert.Equal(pair.Original.Deadline, retained.Deadline);
        Assert.Equal(FirstRefresh, retained.Refresh(pair.Now));

        Assert.False(retained.RefreshPending);
        // Give replica B its own connection pool, independent of A's stalled socket.
        await using var second = new RefreshEndpoint();
        await second.AttachAsync(pair);
        pair.Clock.Advance(31);
        Assert.Equal(pair.Provider.Access, retained.Access(pair.Now));
        Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
        Assert.Empty(endpoint.Received);
        Assert.Single(second.Received);
        Assert.Equal("Bearer " + NextBearer, Assert.Single(pair.Target.Calls).Headers["Authorization"]);
        Assert.Equal(Rotated, (await pair.Grant.ReadAsync(Ct))!.Refresh(pair.Now));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 5)]
    [InlineData(false, 5)]
    public async Task RefreshFormRespectsDeadlineAfterSocketSetup(bool shorterStorage, int remaining)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync(shorterStorage: shorterStorage);
        pair.Clock.Advance((shorterStorage ? 300 : 360) - remaining);
        await using var endpoint = new RefreshEndpoint
        {
            BeforeConnect = _ =>
            {
                pair.Clock.Advance(2);
                return Task.CompletedTask;
            }
        };
        await endpoint.AttachAsync(pair);
        var response = await Call(pair.A, pair.Reference);
        Assert.Equal(1, endpoint.Attempts);
        if (remaining <= 2)
        {
            Assert.Empty(endpoint.Received);
            Assert.NotNull(response["error"]);
            Assert.Empty(pair.Target.Messages);
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            AssertReconnect(await Call(pair.B, pair.Reference));
            Assert.Equal(1, endpoint.Attempts);
        }
        else
        {
            Assert.NotNull(response["result"]);
            Assert.Single(endpoint.Received);
            Assert.Equal("Bearer " + NextBearer, Assert.Single(pair.Target.Calls).Headers["Authorization"]);
            var grant = (await pair.Grant.ReadAsync(Ct))!;
            Assert.Equal(Rotated, grant.Refresh(pair.Now));
            Assert.Equal(pair.Original.Deadline, grant.Deadline);
        }
    }

    private sealed class MarkerCommit : DbTransactionInterceptor
    {
        internal Action? OnCommit;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref OnCommit, null)?.Invoke();
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("lost-ack")]
    [InlineData("expired")]
    public async Task RefreshFormChecksAuthorityAfterMarkerCommit(string fault)
    {
        await using var pair = new RefreshPair(this);
        await pair.StartAsync();
        pair.Clock.Advance(fault == "expired" ? 299 : 61);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var marker = new MarkerCommit();
        var services = pair.Left.Services;
        var options = new DbContextOptionsBuilder<GrantDatabase>(services.GetRequiredService<DbContextOptions<GrantDatabase>>())
            .AddInterceptors(marker).Options;
        var config = graph.Load();
        var store = new PostgresGrantStore(options, services.GetRequiredService<IDataProtectionProvider>(), config, pair.Clock,
            services.GetRequiredService<IMappingRevisions>());
        var portal = config.Portals[Host];
        var access = await BackendAccess.SelectAsync(store, services.GetRequiredService<BackendOAuth>(), portal,
            Assert.Single(portal.Backends), SearchCaller(), pair.Clock, operation.Token);
        Assert.NotNull(access);
        var committed = false;
        await using var endpoint = new RefreshEndpoint
        {
            BeforeConnect = _ =>
            {
                // Arm only after lease acquisition, immediately before the form writer.
                marker.OnCommit = () =>
                {
                    committed = true;
                    if (fault == "lost-ack")
                        throw new TimeoutException();
                    if (fault == "cancel")
                        operation.Cancel();
                    else
                        pair.Clock.Advance(2);
                };
                return Task.CompletedTask;
            }
        };
        await endpoint.AttachAsync(pair);
        if (fault == "lost-ack")
            await Assert.ThrowsAsync<GrantStoreException>(() => access.BearerAsync(null, operation.Token));
        else if (fault == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => access.BearerAsync(null, operation.Token));
        else
            Assert.Null(await access.BearerAsync(null, operation.Token));
        Assert.True(committed);
        Assert.Empty(endpoint.Received);
        Assert.Empty(pair.Target.Messages);
        var retained = await pair.Grant.ReadAsync(Ct);
        if (fault == "expired")
            Assert.Null(retained);
        else
        {
            Assert.NotNull(retained);
            Assert.Equal(fault == "lost-ack", retained.RefreshPending);
            Assert.Equal(pair.Original.Version, retained.Version);
            Assert.Equal(pair.Original.StoredUntil, retained.StoredUntil);
            Assert.True(retained.Approved);
        }

        pair.Provider.TokenTransport = null;
        pair.Provider.Refresh = _ => Task.FromResult(Refreshed());
        if (fault == "cancel")
        {
            Assert.NotNull((await Call(pair.B, pair.Reference))["result"]);
            Assert.Equal(FirstRefresh, Assert.Single(pair.Provider.Submitted));
            Assert.Single(pair.Target.Calls);
        }
        else
        {
            pair.Clock.Advance(31);
            AssertReconnect(await Call(pair.B, pair.Reference));
            Assert.Null(await pair.Grant.ReadAsync(Ct));
            Assert.Empty(pair.Provider.Submitted);
            Assert.Empty(pair.Target.Messages);
        }
    }
}

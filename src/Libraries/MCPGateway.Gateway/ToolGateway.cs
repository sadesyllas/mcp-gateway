using System.Text.Json;
using System.Threading.RateLimiting;
using System.Text.Json.Nodes;
using MCPGateway.Backends;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPGateway.Gateway;

/// <summary>Stateless MCP handlers. Invoke only after routing and portal authorization.</summary>
public sealed class ToolGateway(IHttpContextAccessor contexts, BackendClient clients, CatalogHealth health,
    IDataProtectionProvider protection, TimeProvider time, IMappingRevisions? revisions = null) : IDisposable
{
    private const int BackendConcurrency = 16;
    private readonly PartitionedRateLimiter<string> backends = BackendLimit(BackendConcurrency);
    private readonly PartitionedRateLimiter<string> grantChecks = BackendLimit(BackendConcurrency);
    private readonly PartitionedRateLimiter<string> busyProbes = BackendLimit(4);
    private readonly ConcurrencyLimiter managed = new(new() { PermitLimit = 32, QueueLimit = 0 });

    private static PartitionedRateLimiter<string> BackendLimit(int limit) =>
        PartitionedRateLimiter.Create<string, string>(id =>
            RateLimitPartition.GetConcurrencyLimiter(id, _ => new() { PermitLimit = limit, QueueLimit = 0 }));

    /// <inheritdoc/>
    public void Dispose()
    {
        backends.Dispose();
        grantChecks.Dispose();
        busyProbes.Dispose();
        managed.Dispose();
    }

    private void Busy()
    {
        Http.Response.Headers.RetryAfter = "1";
        Http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        throw new McpProtocolException("Backend busy.", McpErrorCode.InternalError);
    }

    private const int DiscoveryConcurrency = 4;
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);
    private HttpContext Http => contexts.HttpContext ?? throw new InvalidOperationException();
    private PortalDefinition Portal => Http.Features.GetRequiredFeature<PortalDefinition>();

    /// <summary>Reject ambiguous keys and unsolicited continuation parameters before SDK binding.</summary>
    public static bool ValidContinuationFields(JsonRpcRequest request)
    {
        if (request.Params is not JsonObject args)
            return true;
        try
        {
            using var strict = JsonDocument.Parse(args.ToJsonString(), new() { AllowDuplicateProperties = false });
            if (args.ContainsKey("inputRequests"))
                return false;
            if (!args.ContainsKey("requestState") && !args.ContainsKey("inputResponses"))
                return true;
            return request.Method == "tools/call" && args["requestState"]?.GetValueKind() == JsonValueKind.String &&
                args["inputResponses"] is JsonObject { Count: > 0 };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Re-evaluate credentials and discover the authorized catalog for this request.</summary>
    public async ValueTask<ListToolsResult> ListAsync(ListToolsRequestParams? parameters, CancellationToken ct)
    {
        var portal = Portal;
        var caller = Http.Features.GetRequiredFeature<CallerContext>();
        var page = new CatalogPage(protection, portal, caller,
            parameters?.Cursor, time.GetUtcNow(), revisions);
        // HttpContext isn't thread safe. Workers only read this snapshot and
        // select their own explicitly mapped fields from it.
        var headers = new HeaderDictionary(Http.Request.Headers.ToDictionary(StringComparer.OrdinalIgnoreCase)) { IsReadOnly = true };
        using var limit = new CancellationTokenSource(ListTimeout);
        var request = new Request(portal, caller, headers, Http.RequestAborted, limit.Token, page.Key);
        var results = new Result[portal.Backends.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = DiscoveryConcurrency, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, results.Length), options, async (i, cancellation) =>
        {
            results[i] = await ExecuteAsync(request, portal.Backends[i], null, cancellation);
        });

        // Each session enforces its own page, byte and tool budgets, so a failed
        // source cannot consume another's share. Check the combined size before
        // materializing the list even when individual limits are very large.
        var successful = results.Select(r => r.Tools).OfType<ICollection<Tool>>().ToArray();
        if (successful.Length == 0 && results.Any(r => r.Limited))
            Busy();
        if (successful.Sum(t => (long)t.Count) > Array.MaxLength ||
            (successful.Length == 0 && results.Any(r => r.Failed)))
            throw new McpProtocolException("Catalog temporarily unavailable. Retry listing.", McpErrorCode.InternalError);
        var tools = successful.SelectMany(t => t).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        return page.Slice(tools, results.Select(r => r.Binding), time.GetUtcNow());
    }

    /// <summary>Resolve the exact original tool for this request. A call never depends on a prior client list.</summary>
    public async ValueTask<CallToolResult> CallAsync(CallToolRequestParams? call, JsonRpcRequest message, CancellationToken ct)
    {
        if (call?.Name is { Length: <= 128 } && call.Name.IndexOf("__", StringComparison.Ordinal) is > 0 and var separator)
        {
            var started = time.GetUtcNow();
            var prefix = call.Name[..separator];
            var name = call.Name[(separator + 2)..];
            foreach (var backend in Portal.Backends)
            {
                if (Portal.Candidate(backend, prefix) is not { } connection)
                    continue;
                if (!(backend with { Connection = connection }).Permits(name))
                    continue;
                var request = new Request(Portal, Http.Features.GetRequiredFeature<CallerContext>(), Http.Request.Headers, Http.RequestAborted);
                var invocation = new ToolOperation(Http, Portal, backend, name, call, message, time, started);
                var result = await ExecuteAsync(request, backend, invocation, ct);
                if (result.Unselected)
                {
                    // Once discovery has succeeded this operation belongs to that
                    // mapping. A switch between rounds cannot start a second call.
                    if (invocation.Discovered)
                        break;
                    continue;
                }
                if (result.Limited)
                    Busy();
                if (result.HookFailure != null)
                    throw result.HookFailure;
                if (result.Input != null)
                    throw result.Input;
                if (result.HeaderMismatch)
                {
                    Http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    throw new McpProtocolException("Parameter headers do not match the request.", McpErrorCode.HeaderMismatch);
                }
                if (result.Call != null)
                    return result.Call;
                if (result.Reconnect && request.Caller.InteractivePrincipal != null &&
                    (invocation.Discovered || backend.Options.Allow.Contains(name)))
                {
                    using var reconnect = PortalTelemetry.Begin(Operation.Reconnect, backend: backend);
                    reconnect?.Complete(Outcome.Rejected);
                    var guidance = request.Caller.OAuthClientId == null
                        ? $"List tools and reconnect at {Portal.Origin}connections. Then list tools again."
                        : "Reconnect the backend through your client's portal authorization flow, then list tools again.";
                    throw new McpProtocolException(guidance, McpErrorCode.InvalidParams);
                }
                if (result.Failed)
                    throw new McpProtocolException("Backend operation failed.", McpErrorCode.InternalError);
                break;
            }
        }
        using var denied = PortalTelemetry.Begin(Operation.ToolPolicy);
        denied?.Complete(Outcome.Forbidden);
        throw new McpProtocolException("Tool unavailable.", McpErrorCode.InvalidParams);
    }

    private sealed record Request(PortalDefinition Portal, CallerContext Caller, IHeaderDictionary Headers, CancellationToken Aborted,
        CancellationToken ListLimit = default, byte[]? PageKey = null);

    private sealed record Result(ICollection<Tool>? Tools = null, byte[]? Binding = null,
        CallToolResult? Call = null, bool Failed = false, bool HeaderMismatch = false,
        McpProtocolException? HookFailure = null, bool Continue = false, InputRequiredException? Input = null, bool Reconnect = false, bool Limited = false, bool Unselected = false);

    // The timer API has a maximum representable delay, even for a larger configured limit.
    internal static TimeSpan Timeout(BackendDefinition backend) =>
        TimeSpan.FromMilliseconds(Math.Min(backend.Options.Timeout.TotalMilliseconds, uint.MaxValue - 1));

    private async Task<Result> ExecuteAsync(Request request, BackendDefinition backend, ToolOperation? invocation,
        CancellationToken ct)
    {
        // Reference requests already hold a store permit from before authentication.
        var grantLookup = backend.Auth is BackendAuthentication.OAuth && request.Portal.OAuth != null &&
            request.Caller.InteractivePrincipal != null;
        using var database = request.Caller.OAuthClientId == null &&
            (grantLookup || invocation is { Forms: true } or { Resuming: true }) ? managed.AttemptAcquire() : null;
        if (grantLookup && database is { IsAcquired: false })
            return Limited(request, backend, invocation);

        using var slot = backends.AttemptAcquire(backend.Id);
        var limited = !slot.IsAcquired || database is { IsAcquired: false };
        // Keep the reservation through immediate protocol continuations. A 429 must never
        // suggest retrying a request whose first round has already reached the backend.
        var result = await RoundAsync(request, backend, invocation, limited, grantLookup, ct);
        while (result.Continue)
            result = await RoundAsync(request, backend, invocation, limited: false, initialGrantCheck: false, ct);
        return result;
    }

    private Result Limited(Request request, BackendDefinition backend, ToolOperation? invocation)
    {
        using var admission = PortalTelemetry.Begin(Operation.Admission, backend: backend);
        admission?.Complete(Outcome.RateLimited);
        if (invocation == null)
            health.Failed(request.Portal);
        return new(Limited: true);
    }

    private async Task<Result> RoundAsync(Request request, BackendDefinition backend, ToolOperation? invocation,
        bool limited, bool initialGrantCheck, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Aborted, request.ListLimit);
        var token = deadline.Token;
        var operation = PortalTelemetry.Begin(Operation.BackendDiscovery, backend: backend);
        var discovering = false;
        BackendClient.Session? session = null;
        try
        {
            // A busy source still needs an eligibility check before we can skip it.
            // Count those probes within the initial grant checks. Keep both short-lived
            // so a slow provider cannot crowd out checks for ineligible callers.
            using (var probe = initialGrantCheck && limited ? busyProbes.AttemptAcquire(backend.Id) : null)
            using (var check = initialGrantCheck ? grantChecks.AttemptAcquire(backend.Id) : null)
            {
                if (probe is { IsAcquired: false } || check is { IsAcquired: false })
                {
                    operation?.Complete(Outcome.RateLimited);
                    return Limited(request, backend, invocation);
                }
                // Only consume a one-use form handle after admission succeeds.
                if (invocation == null)
                    deadline.CancelAfter(Timeout(backend));
                else if (limited || backend.Choice != null)
                    invocation.Arm(deadline);
                else
                    await invocation.BeginRoundAsync(deadline);
                session = await clients.SelectAsync(request.Portal, request.Caller, backend, request.Headers, token);
            }
            await using var selection = session;
            if (session == null)
            {
                operation?.Complete(Outcome.Rejected);
                return new(Reconnect: backend.Auth is BackendAuthentication.OAuth, Unselected: backend.Choice != null);
            }
            if (limited)
            {
                operation?.Complete(Outcome.RateLimited);
                return Limited(request, backend, invocation);
            }
            if (invocation != null && backend.Choice != null)
            {
                // Multiple selectable mappings can admit this name. Only the current
                // selection may consume a handle, discover tools or dispatch.
                if (!invocation.Selected(session.Mapping))
                    return new(Unselected: true);
                await invocation.BeginRoundAsync(deadline);
            }
            var call = invocation == null ? null : await invocation.PrepareAsync(session, token);
            token.ThrowIfCancellationRequested();
            discovering = true;
            await using var client = await session.ConnectAsync(token);
            var tools = await ToolCatalog.DiscoverAsync(client, session.Mapping, token);
            token.ThrowIfCancellationRequested();
            discovering = false;
            operation?.Complete(Outcome.Success);
            if (call == null)
                return new(Tools: tools.Values, Binding: session.CredentialBinding(request.PageKey!));
            if (!tools.TryGetValue(call.Name, out var tool))
                return new();
            invocation!.Discovered = true;
            if (request.Headers["MCP-Protocol-Version"] == "2026-07-28" &&
                !ParameterHeaders.Match(tool.InputSchema, call.Arguments, request.Headers))
            {
                using var invalid = PortalTelemetry.Begin(Operation.ToolPolicy, backend: backend);
                invalid?.Complete(Outcome.Rejected);
                return new(HeaderMismatch: true);
            }

            token.ThrowIfCancellationRequested();
            operation?.Dispose();
            operation = PortalTelemetry.Begin(Operation.BackendCall, backend: backend);
            if (session.RemainingBytes <= 0)
                throw new InvalidDataException();
            await invocation!.AuthorizeAsync(token);
            var (value, pending) = await session.CallOnceAsync(client, call, invocation.Forms, invocation.AuthorizeAsync, token);
            token.ThrowIfCancellationRequested();
            if (pending != null)
            {
                var input = await invocation.ContinueAsync(pending, session.RemainingBytes, token);
                operation?.Complete(Outcome.Success);
                return new(Continue: input == null, Input: input);
            }
            if (value == null || value.IsError == true)
                return new(Failed: true);
            operation?.Complete(Outcome.Success);
            return new(Call: new CallToolResult { Content = value.Content, StructuredContent = value.StructuredContent });
        }
        catch (Exception)
        {
            // Provider exceptions may contain credentials, caller data or raw JSON-RPC errors.
            var cancelled = ct.IsCancellationRequested || request.Aborted.IsCancellationRequested;
            var refused = session?.Refused == true;
            var reconnect = session?.Reconnect == true;
            operation?.Complete(cancelled ? Outcome.Cancelled : token.IsCancellationRequested ? Outcome.Timeout :
                refused ? Outcome.Forbidden : reconnect ? Outcome.Rejected : Outcome.Unavailable);
            if (cancelled)
                throw new OperationCanceledException(token);
            if (session?.HookFailure is { } failure)
                return new(HookFailure: failure);
            if (reconnect)
                return new(Reconnect: true);
            if (discovering && !refused)
                health.Failed(request.Portal);
            return new(Failed: !discovering || !refused);
        }
        finally
        {
            operation?.Dispose();
        }
    }
}

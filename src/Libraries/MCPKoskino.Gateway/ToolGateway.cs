using MCPKoskino.Backends;
using MCPKoskino.Configuration;
using MCPKoskino.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPKoskino.Gateway;

/// <summary>Stateless MCP handlers. Invoke only after routing and portal authorization.</summary>
public sealed class ToolGateway(IHttpContextAccessor contexts, BackendClient clients, CatalogHealth health)
{
    private const int DiscoveryConcurrency = 4;
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);
    private HttpContext Http => contexts.HttpContext ?? throw new InvalidOperationException();
    private PortalDefinition Portal => Http.Features.GetRequiredFeature<PortalDefinition>();

    /// <summary>Re-evaluate credentials and discover the authorized catalog for this request.</summary>
    public async ValueTask<ListToolsResult> ListAsync(ListToolsRequestParams? parameters, CancellationToken ct)
    {
        if (parameters?.Cursor != null)
            throw new McpProtocolException("List tools again.", McpErrorCode.InvalidParams);
        var portal = Portal;
        var aborted = Http.RequestAborted;
        // HttpContext isn't thread safe. Workers only read this snapshot and
        // select their own explicitly mapped fields from it.
        var headers = new HeaderDictionary(Http.Request.Headers.ToDictionary(StringComparer.OrdinalIgnoreCase)) { IsReadOnly = true };
        using var limit = new CancellationTokenSource(ListTimeout);
        var results = new Result[portal.Backends.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = DiscoveryConcurrency, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, results.Length), options, async (i, cancellation) =>
        {
            results[i] = await ExecuteAsync(portal, portal.Backends[i], headers, null, cancellation, aborted, limit.Token);
        });

        // Each session enforces its own page, byte and tool budgets, so a failed
        // source cannot consume another's share. Check the combined size before
        // materializing the list even when individual limits are very large.
        var successful = results.Select(r => r.Tools).OfType<ICollection<Tool>>().ToArray();
        if (successful.Sum(t => (long)t.Count) > Array.MaxLength ||
            (successful.Length == 0 && results.Any(r => r.Failed)))
            throw new McpProtocolException("Catalog temporarily unavailable. Retry listing.", McpErrorCode.InternalError);
        var tools = successful.SelectMany(t => t).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        return new ListToolsResult { Tools = tools };
    }

    /// <summary>Resolve the exact original tool for this request. A call never depends on a prior client list.</summary>
    public async ValueTask<CallToolResult> CallAsync(CallToolRequestParams? call, CancellationToken ct)
    {
        if (call?.Name != null)
        {
            foreach (var backend in Portal.Backends)
            {
                var prefix = backend.Code + "__";
                if (!call.Name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var name = call.Name[prefix.Length..];
                if (!ToolCatalog.Allowed(backend, name))
                    break;
                var result = await ExecuteAsync(Portal, backend, Http.Request.Headers, new CallToolRequestParams
                {
                    Name = name,
                    Arguments = call.Arguments
                }, ct, Http.RequestAborted);
                if (result.HeaderMismatch)
                {
                    Http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    throw new McpProtocolException("Parameter headers do not match the request.", McpErrorCode.HeaderMismatch);
                }
                if (result.Call != null)
                    return result.Call;
                if (result.Failed)
                    throw new McpProtocolException("Backend operation failed.", McpErrorCode.InternalError);
                break;
            }
        }
        using var denied = PortalTelemetry.Begin(Operation.ToolPolicy);
        denied?.Complete(Outcome.Forbidden);
        throw new McpProtocolException("Tool unavailable.", McpErrorCode.InvalidParams);
    }

    private sealed record Result(ICollection<Tool>? Tools = null, CallToolResult? Call = null, bool Failed = false, bool HeaderMismatch = false);

    private async Task<Result> ExecuteAsync(PortalDefinition portal, BackendDefinition backend, IHeaderDictionary headers,
        CallToolRequestParams? call, CancellationToken ct, CancellationToken aborted, CancellationToken listLimit = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, aborted, listLimit);
        // The timer API has a maximum representable delay, even for a larger configured limit.
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(backend.Options.Timeout.TotalMilliseconds, uint.MaxValue - 1)));
        var token = deadline.Token;
        var operation = PortalTelemetry.Begin(Operation.BackendDiscovery, backend: backend);
        var dispatched = false;
        BackendClient.Session? session = null;
        try
        {
            await using var selection = session = clients.Select(backend, headers, token);
            if (session == null)
            {
                operation?.Complete(Outcome.Rejected);
                return new();
            }
            token.ThrowIfCancellationRequested();
            await using var client = await session.ConnectAsync(token);
            var tools = await ToolCatalog.DiscoverAsync(client, backend, token);
            token.ThrowIfCancellationRequested();
            operation?.Complete(Outcome.Success);
            if (call == null)
                return new(Tools: tools.Values);
            if (!tools.TryGetValue(call.Name, out var tool))
                return new();
            if (headers["MCP-Protocol-Version"] == "2026-07-28" &&
                !ParameterHeaders.Match(tool.InputSchema, call.Arguments, headers))
            {
                using var invalid = PortalTelemetry.Begin(Operation.ToolPolicy, backend: backend);
                invalid?.Complete(Outcome.Rejected);
                return new(HeaderMismatch: true);
            }

            token.ThrowIfCancellationRequested();
            operation?.Dispose();
            operation = PortalTelemetry.Begin(Operation.BackendCall, backend: backend);
            dispatched = true;
            var value = await session.CallOnceAsync(client, call, token);
            if (value == null)
            {
                operation?.Complete(Outcome.Rejected);
                return new(Call: new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = "This tool requires an unsupported interaction." }]
                });
            }
            if (value.IsError == true)
                return new(Failed: true);
            operation?.Complete(Outcome.Success);
            return new(Call: new CallToolResult { Content = value.Content, StructuredContent = value.StructuredContent });
        }
        catch (Exception)
        {
            // Provider exceptions may contain credentials, caller data or raw JSON-RPC errors.
            var cancelled = ct.IsCancellationRequested || aborted.IsCancellationRequested;
            var refused = session?.Refused == true;
            operation?.Complete(cancelled ? Outcome.Cancelled : token.IsCancellationRequested ? Outcome.Timeout :
                refused ? Outcome.Forbidden : Outcome.Unavailable);
            if (cancelled)
                throw new OperationCanceledException(token);
            if (!dispatched && !refused)
                health.Failed(portal);
            return new(Failed: dispatched || !refused);
        }
        finally
        {
            operation?.Dispose();
        }
    }
}

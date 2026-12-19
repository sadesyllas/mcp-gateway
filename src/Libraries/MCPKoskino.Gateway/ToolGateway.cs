using MCPKoskino.Backends;
using MCPKoskino.Configuration;
using MCPKoskino.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPKoskino.Gateway;

/// <summary>Stateless MCP handlers. Invoke only after routing and portal authorization.</summary>
public sealed class ToolGateway(IHttpContextAccessor contexts, BackendClient clients)
{
    private HttpContext Http => contexts.HttpContext ?? throw new InvalidOperationException();
    private PortalDefinition Portal => Http.Features.GetRequiredFeature<PortalDefinition>();

    /// <summary>Re-evaluate credentials and discover the authorized catalog for this request.</summary>
    public async ValueTask<ListToolsResult> ListAsync(ListToolsRequestParams? parameters, CancellationToken ct)
    {
        if (parameters?.Cursor != null)
            throw new McpProtocolException("List tools again.", McpErrorCode.InvalidParams);
        var tools = new List<Tool>();
        var failed = false;
        var completed = false;
        foreach (var backend in Portal.Backends)
        {
            var result = await ExecuteAsync(backend, null, ct);
            if (result.Tools != null)
            {
                completed = true;
                tools.AddRange(result.Tools);
            }
            failed |= result.Failed;
        }
        if (failed && !completed)
            throw new McpProtocolException("Catalog temporarily unavailable. Retry listing.", McpErrorCode.InternalError);
        return new ListToolsResult { Tools = tools.OrderBy(t => t.Name, StringComparer.Ordinal).ToList() };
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
                var result = await ExecuteAsync(backend, new CallToolRequestParams
                {
                    Name = name,
                    Arguments = call.Arguments
                }, ct);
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

    private sealed record Result(IEnumerable<Tool>? Tools = null, CallToolResult? Call = null, bool Failed = false, bool HeaderMismatch = false);

    private async Task<Result> ExecuteAsync(BackendDefinition backend, CallToolRequestParams? call, CancellationToken ct)
    {
        var aborted = Http.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, aborted);
        // The timer API has a maximum representable delay, even for a larger configured limit.
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(backend.Options.Timeout.TotalMilliseconds, uint.MaxValue - 1)));
        var token = deadline.Token;
        var operation = PortalTelemetry.Begin(Operation.BackendDiscovery, backend: backend);
        var dispatched = false;
        BackendClient.Session? session = null;
        try
        {
            await using var selection = session = clients.Select(backend, Http.Request.Headers, token);
            if (session == null)
            {
                operation?.Complete(Outcome.Rejected);
                return new();
            }
            await using var client = await session.ConnectAsync(token);
            var tools = await ToolCatalog.DiscoverAsync(client, backend, token);
            operation?.Complete(Outcome.Success);
            if (call == null)
                return new(Tools: tools.Values);
            if (!tools.TryGetValue(call.Name, out var tool))
                return new();
            if (Http.Request.Headers["MCP-Protocol-Version"] == "2026-07-28" &&
                !ParameterHeaders.Match(tool.InputSchema, call.Arguments, Http.Request.Headers))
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
            return new(Failed: dispatched || !refused);
        }
        finally
        {
            operation?.Dispose();
        }
    }
}

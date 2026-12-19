using MCPKoskino.Observability;
using MCPKoskino.Configuration;

namespace MCPKoskino.Portal.Host;

internal static class PortalRouting
{
    internal static Task InvokeAsync(HttpContext context, PortalConfiguration? graph, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<Program.Probe>() is not null)
            return next(context);
        using (var decision = PortalTelemetry.Begin(Operation.Routing))
        {
            var status = Route(context, graph);
            if (context.Features.Get<PortalDefinition>() is { } portal)
                decision?.Routed(portal);
            decision?.Complete(status);
            if (status != StatusCodes.Status200OK)
            {
                context.Response.StatusCode = status;
                return Task.CompletedTask;
            }
        }
        return next(context);
    }

    private static int Route(HttpContext context, PortalConfiguration? graph)
    {
        if (graph is null)
            return StatusCodes.Status503ServiceUnavailable;

        var request = context.Request;
        var headers = request.Headers;
        var peer = context.Connection.RemoteIpAddress?.MapToIPv6().ToString();
        var authority = request.Host.Value ?? string.Empty;
        var https = request.IsHttps;
        if (peer is not null && graph.TrustedProxies.Contains(peer))
        {
            // Accept exactly one hop. The configured proxy must overwrite client-supplied fields.
            // Inspect individual values because joining headers can discard empty duplicates.
            if (headers.TryGetValue("X-Forwarded-Host", out var host))
            {
                if (host is not [string singleHost])
                    return StatusCodes.Status400BadRequest;
                authority = singleHost;
            }
            if (headers.TryGetValue("X-Forwarded-Proto", out var proto))
                https = proto is [string scheme] && scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        }

        if (authority.EndsWith(":443", StringComparison.Ordinal) && authority.IndexOf(':') == authority.Length - 4)
            authority = authority[..^4];
        if (!graph.Portals.TryGetValue(authority, out var portal))
            return StatusCodes.Status404NotFound;
        if (!https)
            return StatusCodes.Status400BadRequest;

        var canonical = portal.Origin.GetLeftPart(UriPartial.Authority);
        if (headers.TryGetValue("Origin", out var origin) &&
            (origin is not [string value] || !value.Equals(canonical, StringComparison.OrdinalIgnoreCase)))
            return StatusCodes.Status403Forbidden;

        // Downstream URL generation must never see raw forwarding data or public aliases.
        headers.Remove("Forwarded");
        headers.Remove("X-Forwarded-Host");
        headers.Remove("X-Forwarded-Proto");
        headers.Remove("X-Forwarded-Prefix");
        request.Scheme = portal.Origin.Scheme;
        request.Host = new HostString(portal.Origin.Authority);
        context.Features.Set(portal);
        return StatusCodes.Status200OK;
    }
}

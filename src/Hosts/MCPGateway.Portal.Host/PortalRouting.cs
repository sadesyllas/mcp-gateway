using MCPGateway.OAuth;
using Microsoft.AspNetCore.Http.Features;
using MCPGateway.Observability;
using MCPGateway.Configuration;

namespace MCPGateway.Portal.Host;

internal static class PortalRouting
{
    internal static Task InvokeAsync(HttpContext context, PortalConfiguration? graph, RequestDelegate next)
    {
        if (ProviderHandoff.IsRoute(context.Request) || OAuthEndpoints.IsBackendReturn(context.Request))
            OAuthEndpoints.PrepareRoute(context);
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
        var probe = context.GetEndpoint()?.Metadata.GetMetadata<Program.Probe>() != null;
        if (graph is null)
            return probe ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;

        var request = context.Request;
        var headers = request.Headers;
        var peer = context.Connection.RemoteIpAddress?.MapToIPv6().ToString();
        var authority = request.Host.Value ?? string.Empty;
        var https = request.IsHttps;
        if (peer is not null && (graph.TrustAllProxies || graph.TrustedProxies.Contains(peer)))
        {
            // Accept exactly one hop. The configured proxy must overwrite client-supplied fields.
            // Inspect individual values because joining headers can discard empty duplicates.
            if (headers.TryGetValue("X-Forwarded-Host", out var forwarded))
            {
                if (forwarded is not [string singleHost] || singleHost.Length == 0 ||
                    singleHost.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':')) ||
                    !Uri.TryCreate("https://" + singleHost, UriKind.Absolute, out _) || singleHost.EndsWith(':'))
                    return StatusCodes.Status400BadRequest;
                authority = singleHost;
            }
            if (headers.TryGetValue("X-Forwarded-Proto", out var proto))
            {
                if (proto is not [string scheme] || !scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                    !scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
                    return StatusCodes.Status400BadRequest;
                https = scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (authority.EndsWith(":443", StringComparison.Ordinal) && authority.IndexOf(':') == authority.Length - 4)
            authority = authority[..^4];
        graph.Portals.TryGetValue(authority, out var portal);
        if (probe)
            return portal == null && authority.Equals(graph.CallbackAuthority, StringComparison.OrdinalIgnoreCase)
                ? StatusCodes.Status404NotFound : StatusCodes.Status200OK;
        var handoff = ProviderHandoff.IsRoute(request);
        var path = request.Path.Value!;
        var exact = handoff || OAuthEndpoints.IsBackendReturn(request);
        if (exact && context.Features.Get<IHttpRequestFeature>()?.RawTarget?.Split('?', 2)[0] != path)
            return StatusCodes.Status400BadRequest;
        var callback = handoff && ProviderHandoff.OnCallbackHost(path);
        if (callback ? !authority.Equals(graph.CallbackAuthority, StringComparison.OrdinalIgnoreCase) :
            portal == null || exact && !authority.Equals(portal.Origin.Authority, StringComparison.OrdinalIgnoreCase))
            return StatusCodes.Status404NotFound;
        if (!https)
            return StatusCodes.Status400BadRequest;

        var host = callback ? graph.CallbackAuthority! : portal!.Origin.Authority;
        var canonical = "https://" + host;
        if (headers.TryGetValue("Origin", out var origin) &&
            (origin is not [string value] || !value.Equals(canonical, StringComparison.OrdinalIgnoreCase)))
            return StatusCodes.Status403Forbidden;

        // A host-only login cookie must be set on the canonical portal.
        if (!handoff && portal?.OAuth != null && path is "/connections" or "/authorize" &&
            !authority.Equals(host, StringComparison.OrdinalIgnoreCase))
            return StatusCodes.Status400BadRequest;

        // Downstream URL generation must never see raw forwarding data or public aliases.
        headers.Remove("Forwarded");
        headers.Remove("X-Forwarded-Host");
        headers.Remove("X-Forwarded-Proto");
        headers.Remove("X-Forwarded-Prefix");
        request.Scheme = Uri.UriSchemeHttps;
        request.Host = new HostString(host);
        if (!handoff)
            context.Features.Set(portal);
        return StatusCodes.Status200OK;
    }
}

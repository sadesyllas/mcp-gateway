using MCPGateway.Configuration;
using MCPGateway.OAuth;

namespace MCPGateway.Portal.Host;

// Only files embedded at build time can be served. Never expose the working
// directory, configuration mounts, signing keys or private callback host.
internal static class PortalAssets
{
    private static readonly Dictionary<string, string> Types = new()
    {
        [".css"] = "text/css",
        [".svg"] = "image/svg+xml",
        [".js"] = "text/javascript",
        [".wasm"] = "application/wasm",
        [".riv"] = "application/octet-stream",
        [".txt"] = "text/plain"
    };

    internal static void Register(IServiceCollection services)
    {
        var assembly = typeof(PortalAssets).Assembly;
        using var reader = new StreamReader(assembly.GetManifestResourceStream("Assets/mist.svg")!);
        services.AddSingleton(new PortalPage.Art(reader.ReadToEnd(),
            assembly.GetManifestResourceInfo("Assets/harbor.riv") != null));
    }

    internal static void Map(WebApplication app)
    {
        var assembly = typeof(PortalAssets).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith("Assets/", StringComparison.Ordinal) ||
                !Types.TryGetValue(Path.GetExtension(resource), out var type))
                continue;

            var path = "/art/" + Path.GetFileName(resource);
            app.MapGet(path, (HttpContext http) =>
            {
                if (http.Features.Get<PortalDefinition>()?.OAuth is null || http.Request.Path.Value != path ||
                    http.Request.QueryString.HasValue)
                    return Results.NotFound();
                http.Response.Headers.XContentTypeOptions = "nosniff";
                http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                http.Response.Headers.CacheControl = "private, no-cache";
                return Results.Stream(assembly.GetManifestResourceStream(resource)!, type);
            });
        }
    }
}

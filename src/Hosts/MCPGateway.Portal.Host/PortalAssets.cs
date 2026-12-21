using MCPGateway.Configuration;

namespace MCPGateway.Portal.Host;

// Only files embedded at build time can be served. Never expose the working
// directory, configuration mounts, signing keys or private callback host.
internal static class PortalAssets
{
    internal static void Map(WebApplication app)
    {
        var assembly = typeof(PortalAssets).Assembly;
        MapFile("portal.css", "text/css");
        MapFile("mark.svg", "image/svg+xml");

        void MapFile(string file, string type)
        {
            var path = "/art/" + file;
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
                return Results.Stream(assembly.GetManifestResourceStream("Assets/" + file)!, type);
            });
        }
    }
}

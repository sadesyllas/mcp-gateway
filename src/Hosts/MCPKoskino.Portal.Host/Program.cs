using MCPKoskino.Core;

namespace MCPKoskino.Portal.Host;

/// <summary>Composes the portal and runs Kestrel under the generic host lifetime.</summary>
public static class Program
{
    /// <summary>Runs until shutdown is requested and in-flight requests have drained.</summary>
    public static Task Main(string[] args) => CreateApplication(args).RunAsync();

    /// <summary>Builds an unstarted portal. The caller owns its lifetime and disposal.</summary>
    public static WebApplication CreateApplication(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Framework request logging can expose query strings and other caller-supplied data.
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Text($"{Product.Name} live"));
        app.MapGet("/health/ready", (IHostApplicationLifetime lifetime) =>
            lifetime.ApplicationStopping.IsCancellationRequested
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Text($"{Product.Name} ready"));

        return app;
    }
}

using MCPKoskino.Gateway;
using MCPKoskino.Backends;
using MCPKoskino.Observability;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Identity;
using MCPKoskino.OAuth;
using MCPKoskino.Grants;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using Microsoft.AspNetCore.HttpOverrides;

namespace MCPKoskino.Portal.Host;

/// <summary>Composes the portal and runs Kestrel under the generic host lifetime.</summary>
public static class Program
{
    /// <summary>Run until shutdown, or validate configuration without opening a listener using --validate.</summary>
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--validate", ..])
        {
            var builder = CreateBuilder(args[1..]);
            if (Load(builder, out _, out _) is not { } graph)
                return 1;
            // Offline validation cannot infer the issuer's advertised response capability.
            foreach (var (portal, backend) in graph.Portals.Values.Where(p => p.OAuth != null)
                .SelectMany(p => p.Backends.Select(b => (Portal: p, Backend: b)))
                .DistinctBy(pair => pair.Backend.Id).OrderBy(pair => pair.Backend.Id, StringComparer.Ordinal))
            {
                if (backend.Auth is not BackendAuthentication.OAuth auth)
                    continue;
                Console.WriteLine($"{backend.Id} with advertised response iss: {BackendReturn.Redirect(portal, auth.Issuer, true)}");
                Console.WriteLine($"{backend.Id} otherwise: {BackendReturn.Redirect(portal, auth.Issuer, false)}");
            }
            Console.WriteLine($"{Product.Name} configuration valid");
            return 0;
        }

        await using var app = CreateApplication(args);
        await app.RunAsync();
        return 0;
    }

    private static WebApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Framework request logging can expose query strings and other caller-supplied data.
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = Admission.BodyLimit);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(65));
        // Keep ASPNETCORE_FORWARDEDHEADERS_ENABLED from rewriting the peer before our trust check.
        builder.Services.PostConfigure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.None);
        return builder;
    }

    private static PortalConfiguration? Load(WebApplicationBuilder builder, out string? failure,
        out OAuthCredentials? credentials)
    {
        credentials = null;
        try
        {
            var configuration = builder.Configuration;
            var directory = configuration["SecretDirectory"] ?? "/run/secrets";
            var graph = ConfigurationLoader.Load(configuration["ConfigDirectory"] ?? "config", directory);
            if (graph.Portals.Values.Any(p => p.OAuth is not null))
                credentials = OAuthCredentials.Load(directory);
            foreach (var warning in graph.Warnings)
                Console.Error.WriteLine(warning);
            failure = null;
            return graph;
        }
        catch (Exception error) when (error is ConfigurationException or InvalidDataException)
        {
            failure = error.Message;
            Console.Error.WriteLine(failure);
            return null;
        }
    }

    /// <summary>Builds an unstarted portal. Invalid configuration leaves only health probes available.</summary>
    /// <param name="args">Host options and configuration paths.</param>
    /// <param name="time">Optional shared application clock for deterministic integration tests.</param>
    public static WebApplication CreateApplication(string[] args, TimeProvider? time = null)
    {
        var builder = CreateBuilder(args);
        if (time != null)
            builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(_ => new PortalTelemetry(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]));
        var graph = Load(builder, out var failure, out var credentials);
        if (graph is not null)
        {
            builder.Services.AddSingleton(graph);
            builder.Services.AddSingleton<Admission>();
            builder.Services.AddPortalAuthentication(graph, credentials);
            if (credentials != null)
                builder.Services.AddGrants(graph, credentials.RuntimeConnection, credentials.ConnectionString);
            BackendClient.Register(builder.Services, graph);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<CatalogHealth>();
            builder.Services.AddSingleton<ToolGateway>();
            builder.Services.AddMcpServer(options => options.ServerInfo = new Implementation
            {
                Name = Product.Name,
                Version = typeof(Program).Assembly.GetName().Version!.ToString()
            }).WithHttpTransport(options =>
            {
                options.SessionMode = HttpServerSessionMode.Stateless;
                options.ConfigureSessionOptions = (http, server, _) =>
                {
                    server.ServerInstructions = ConnectionRequests.Instructions(http);
                    return Task.CompletedTask;
                };
            }).WithMessageFilters(filters => filters.AddIncomingFilter(next => async (message, ct) =>
            {
                var operation = (message.JsonRpcMessage as JsonRpcRequest)?.Method switch
                {
                    "initialize" or "server/discover" => Operation.Discovery,
                    "tools/list" => Operation.List,
                    "tools/call" => Operation.Call,
                    _ => (Operation?)null
                };
                using var scope = operation is { } known ? PortalTelemetry.Begin(known) : null;
                if (message.JsonRpcMessage is JsonRpcRequest request && !ToolGateway.ValidContinuationFields(request))
                {
                    await message.Server.SendMessageAsync(new JsonRpcError
                    {
                        Id = request.Id,
                        Error = new() { Code = -32602, Message = "Invalid continuation." }
                    }, ct);
                    return;
                }
                if (operation is Operation.Discovery or Operation.List &&
                    message.Services?.GetRequiredService<IHttpContextAccessor>().HttpContext is { } http)
                    await ConnectionRequests.RecordAsync(http, ct);
                await next(message, ct);
            }).AddOutgoingFilter(next => async (message, ct) =>
            {
                await next(message, ct);
                if (message.JsonRpcMessage is JsonRpcResponse or JsonRpcError)
                    PortalTelemetry.ProtocolResponse(message.JsonRpcMessage is JsonRpcResponse);
            }))
              .WithListToolsHandler((request, ct) => request.Services!.GetRequiredService<ToolGateway>().ListAsync(request.Params, ct))
              .WithCallToolHandler((request, ct) => request.Services!.GetRequiredService<ToolGateway>().CallAsync(request.Params, request.JsonRpcRequest, ct));
        }

        var app = builder.Build();
        var telemetry = app.Services.GetRequiredService<PortalTelemetry>();
        app.Use(async (http, next) =>
        {
            using var request = telemetry.Request(http.Request.Headers["traceparent"].ToString());
            await next(http);
            if (http.RequestAborted.IsCancellationRequested)
                request.Complete(Outcome.Cancelled);
            else
                request.Complete(http.Response.StatusCode);
        });
        // The default development exception page includes request headers and cookies.
        // Keep unexpected failures opaque even when running locally with real credentials.
        app.UseExceptionHandler(errors => errors.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        }));
        app.UseRouting();
        app.Use((context, next) => PortalRouting.InvokeAsync(context, graph, next));
        if (graph is not null)
        {
            var admission = app.Services.GetRequiredService<Admission>();
            app.Use(admission.AdmitAsync);
            app.UsePortalAuthentication();
            app.UseAuthorization();
            app.Use(admission.AuthorizedAsync);
            app.MapMcp("/mcp").RequireAuthorization(DirectEntra.Policy);
        }
        app.MapGet("/health/live", () => Results.Text($"{Product.Name} live")).WithMetadata(new Probe());
        app.MapGet("/health/ready", async (CancellationToken ct) =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if (failure == null && !app.Lifetime.ApplicationStopping.IsCancellationRequested &&
                    await OAuthProxy.ReadyAsync(app.Services, deadline.Token) &&
                    await GrantStorage.ReadyAsync(app.Services, deadline.Token) &&
                    !app.Lifetime.ApplicationStopping.IsCancellationRequested)
                    return Results.Text($"{Product.Name} ready");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            return Results.Text(failure, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).WithMetadata(new Probe());

        return app;
    }

    internal sealed class Probe;
}

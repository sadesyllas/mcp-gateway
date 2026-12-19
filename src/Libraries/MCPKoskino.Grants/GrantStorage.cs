using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MCPKoskino.Grants;

/// <summary>Install alongside the proxy, using the same primary and protected key ring.</summary>
public static class GrantStorage
{
    /// <summary>Use the shared database for configured grants and resumable calls.</summary>
    public static void AddGrants(this IServiceCollection services, PortalConfiguration graph, string connection, string migrationConnection)
    {
        var grants = graph.Portals.Values.Any(p => p.OAuth != null && p.Backends.Any(b => b.Auth is BackendAuthentication.OAuth));
        if (!grants && !graph.Portals.Values.Any(p => p.Backends.Any(b => b.Auth is BackendAuthentication.Headers)))
            return;
        services.AddSingleton(GrantDatabase.Options(connection));
        services.AddSingleton<IContinuationStore, PostgresContinuations>();
        if (grants)
        {
            services.AddSingleton<IGrantStore, PostgresGrantStore>();
            services.AddSingleton<IBackendRegistrationStore, PostgresRegistrations>();
        }
        services.AddHostedService(provider => new GrantCleanup(
            provider.GetRequiredService<DbContextOptions<GrantDatabase>>(), provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<Observability.PortalTelemetry>(), GrantDatabase.Options(migrationConnection)));
    }

    /// <summary>Join a short browser action on the same primary. The caller owns commit or rollback.
    /// Discard this view and all its handles before disposing the transaction.</summary>
    public static IGrantStore Enlist(IGrantStore grants, System.Data.Common.DbTransaction transaction) =>
        new PostgresGrantStore.Enlisted((PostgresGrantStore)grants, transaction);

    /// <summary>Check backend tables without reading credential payloads.</summary>
    public static async Task<bool> ReadyAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<DbContextOptions<GrantDatabase>>() is not { } options)
            return true;
        await using var db = new GrantDatabase(options);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM backend_auth.continuations WHERE false FOR UPDATE", ct);
            if (services.GetService<IGrantStore>() != null)
                await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM backend_auth.grants, backend_auth.logins, backend_auth.registrations WHERE false FOR UPDATE", ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}

using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MCPKoskino.Grants;

/// <summary>Install alongside the proxy, using the same primary and protected key ring.</summary>
public static class GrantStorage
{
    /// <summary>Only portals with interactive OAuth backends need migrations and retention.</summary>
    public static void AddGrants(this IServiceCollection services, PortalConfiguration graph, string connection)
    {
        if (!graph.Portals.Values.Any(p => p.OAuth != null && p.Backends.Any(b => b.Auth is BackendAuthentication.OAuth)))
            return;
        services.AddSingleton(GrantDatabase.Options(connection));
        services.AddSingleton<IGrantStore, PostgresGrantStore>();
        services.AddHostedService<GrantCleanup>();
    }

    /// <summary>Check both backend tables without reading credential payloads.</summary>
    public static async Task<bool> ReadyAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<DbContextOptions<GrantDatabase>>() is not { } options)
            return true;
        await using var db = new GrantDatabase(options);
        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                SELECT 1 FROM backend_auth.grants, backend_auth.logins WHERE false FOR UPDATE
                """, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}

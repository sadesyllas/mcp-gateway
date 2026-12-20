using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace MCPGateway.Grants;

/// <summary>Install alongside the proxy, using the same primary and protected key ring.</summary>
public static class GrantStorage
{
    /// <summary>Use the shared database for configured grants and resumable calls.</summary>
    public static void AddGrants(this IServiceCollection services, PortalConfiguration graph, string connection, string migrationConnection)
    {
        var grants = graph.Portals.Values.Any(p => p.OAuth != null && p.Backends.Any(b => b.Auth is BackendAuthentication.OAuth));
        // Reconcile removals even when the final mapping disappears.
        var revisions = new MappingRevisions(graph);
        services.AddSingleton(revisions);
        services.AddSingleton<IMappingRevisions>(revisions);
        var guard = new DeploymentGuard(connection, revisions);
        services.AddSingleton<IHostedService>(_ => guard);
        services.AddSingleton<DbConnectionInterceptor>(guard);
        var options = new DbContextOptionsBuilder<GrantDatabase>(GrantDatabase.Options(connection))
            .AddInterceptors(guard).Options;
        if (grants || graph.Portals.Values.Any(p => p.Backends.Any(b => b.Auth is BackendAuthentication.Headers)))
        {
            services.AddSingleton(options);
            services.AddSingleton<IContinuationStore, PostgresContinuations>();
        }
        if (grants)
        {
            services.AddSingleton<IGrantStore, PostgresGrantStore>();
            services.AddSingleton<IBackendRegistrationStore, PostgresRegistrations>();
        }
        services.AddHostedService(provider => new GrantCleanup(
            options, provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<Observability.PortalTelemetry>(), GrantDatabase.Options(migrationConnection), revisions, graph,
            provider.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()));
    }

    /// <summary>Protected snapshot from the confirmation page. Compare the credential version
    /// only when removing or replacing credentials. Consent survives routine rotation.
    /// RequireBefore receives each deadline the caller must still enforce after
    /// subsequent writes in the same transaction, including deadlines of deleted rows.</summary>
    public sealed record Confirmation(IReadOnlyList<ConnectionStatus.Access> Access, Guid? Version,
        Action<DateTimeOffset> RequireBefore);

    /// <summary>Join a short browser action on the same primary. The caller owns commit or rollback.
    /// Destructive actions must be covered by the access displayed to the owner.
    /// Discard this view and all its handles before disposing the transaction.</summary>
    public static IGrantStore Enlist(IGrantStore grants, System.Data.Common.DbTransaction transaction,
        Confirmation displayed) =>
        new PostgresGrantStore.Enlisted((PostgresGrantStore)grants, transaction, displayed);

    /// <summary>Commit a consumed provider result with its browser cancellation fence, after all external calls.</summary>
    public static IGrantTransaction Enlist(IGrantTransaction claim, System.Data.Common.DbTransaction transaction,
        Confirmation displayed) =>
        ((PostgresGrant.TransactionClaim)claim).Enlist(transaction, displayed);

    /// <summary>Check backend tables without reading credential payloads.</summary>
    public static async Task<bool> ReadyAsync(IServiceProvider services, CancellationToken ct)
    {
        if (services.GetService<DbContextOptions<GrantDatabase>>() is not { } options)
            return true;
        await using var db = new GrantDatabase(options);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM backend_auth.continuations, backend_auth.named_mappings WHERE false FOR UPDATE", ct);
            if (services.GetService<IGrantStore>() != null)
                await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM backend_auth.named_grants, backend_auth.logins, backend_auth.registrations WHERE false FOR UPDATE", ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}

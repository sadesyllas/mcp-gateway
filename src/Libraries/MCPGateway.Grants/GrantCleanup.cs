using MCPGateway.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace MCPGateway.Grants;

internal sealed class GrantCleanup(DbContextOptions<GrantDatabase> options, TimeProvider time,
    PortalTelemetry telemetry, DbContextOptions<GrantDatabase>? migration = null, MappingRevisions? revisions = null) : BackgroundService
{
    internal const int BatchSize = 100;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = new GrantDatabase(migration ?? options);
            await db.Database.MigrateAsync(cancellationToken);
            if (revisions != null)
                await revisions.InitializeAsync(db, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new InvalidOperationException("Backend store setup failed.");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var backlog = await SweepAsync(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(backlog ? 1 : 60), time, stoppingToken);
        }
    }

    // Only fixed table names below enter the statement. Lock at most one batch per table.
    // An in-flight renewal is skipped, and a renewed row no longer matches the outer predicate.
    private static string Batch(string table) => $$"""
        DELETE FROM backend_auth.{{table}} AS target
        WHERE target."ExpiresAt" <= {0} AND target.ctid IN (
            SELECT ctid FROM backend_auth.{{table}}
            WHERE "ExpiresAt" <= {0} ORDER BY "ExpiresAt" LIMIT {1} FOR UPDATE SKIP LOCKED)
        """;

    internal async Task<bool> SweepAsync(CancellationToken ct)
    {
        using var scope = telemetry.Cleanup();
        try
        {
            await using var db = new GrantDatabase(options);
            var now = await db.NowAsync(time, ct);
            var removed = 0;
            foreach (var table in new[] { "logins", "named_grants", "continuations" })
                removed += await db.Database.ExecuteSqlRawAsync(Batch(table), [now, BatchSize], ct);
            var backlog = await db.Logins.AnyAsync(l => l.ExpiresAt <= now, ct)
                || await db.Continuations.AnyAsync(c => c.ExpiresAt <= now, ct)
                || await db.Grants.AnyAsync(g => g.ExpiresAt <= now, ct);
            telemetry.CleanupResult(removed, backlog);
            scope.Complete(Outcome.Success);
            return backlog;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            scope.Complete(Outcome.Cancelled);
            throw;
        }
        catch (Exception)
        {
            scope.Complete(Outcome.Unavailable);
            return false;
        }
    }
}

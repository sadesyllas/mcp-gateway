using MCPGateway.Configuration;
using MCPGateway.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace MCPGateway.Grants;

internal sealed class GrantCleanup(DbContextOptions<GrantDatabase> options, TimeProvider time,
    PortalTelemetry telemetry, DbContextOptions<GrantDatabase>? migration = null, MappingRevisions? revisions = null,
    PortalConfiguration? graph = null) : BackgroundService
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

    internal async Task<bool> SweepAsync(CancellationToken ct)
    {
        var grants = await SweepStoreAsync(false, ct);
        return graph != null && await SweepStoreAsync(true, ct) || grants;
    }

    private async Task<bool> SweepStoreAsync(bool oauth, CancellationToken ct)
    {
        using var scope = telemetry.Cleanup(oauth);
        try
        {
            await using var db = new GrantDatabase(options);
            var now = await db.NowAsync(time, ct);
            var backlog = false;
            foreach (var batch in oauth ? CleanupBatch.OAuth(graph!, now) : CleanupBatch.Expired(now))
            {
                var removed = await batch.RunAsync(db, ct);
                var lag = await batch.LagAsync(db, now, ct);
                backlog |= lag.HasValue;
                telemetry.CleanupResult(batch.Name, removed, lag);
            }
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

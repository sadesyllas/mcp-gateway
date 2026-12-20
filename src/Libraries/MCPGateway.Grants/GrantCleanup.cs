using MCPGateway.Configuration;
using MCPGateway.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace MCPGateway.Grants;

internal sealed class GrantCleanup(DbContextOptions<GrantDatabase> options, TimeProvider time,
    PortalTelemetry telemetry, DbContextOptions<GrantDatabase>? migration = null, MappingRevisions? revisions = null,
    PortalConfiguration? graph = null, IHostApplicationLifetime? lifetime = null) : BackgroundService
{
    internal const int BatchSize = 100;
    private GrantDatabase? lease;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (lease != null)
            await lease.DisposeAsync();
    }

    public override void Dispose()
    {
        base.Dispose();
        lease?.Dispose();
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = new GrantDatabase(migration ?? options);
            lease = await DeploymentLease.AcquireAsync(db.Database.GetConnectionString()!, false, cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            if (revisions != null)
                await revisions.InitializeAsync(db, cancellationToken);
        }
        catch (Exception e)
        {
            if (lease != null)
                await lease.DisposeAsync();
            if (e is OperationCanceledException)
                throw;
            throw new InvalidOperationException("Backend store setup failed.");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (lifetime != null)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = lifetime.ApplicationStarted.Register(() => ready.TrySetResult());
                await ready.Task.WaitAsync(stoppingToken);
            }
            while (!stoppingToken.IsCancellationRequested)
            {
                var backlog = await SweepAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(backlog ? 1 : 60), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // A drained host can stop in the middle of any batch or wait.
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
            // Token eligibility depends on other records in its family. Independent
            // expirations can take a fresh snapshot after locking the deployment,
            // so overlapping workers skip committed deletions without aborting.
            var isolation = oauth ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted;
            foreach (var batch in oauth ? CleanupBatch.OAuth(graph!, now) : CleanupBatch.Expired(now))
            {
                var removed = await ApplyBatchAsync(db, batch, isolation, ct);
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

    private async Task<int> ApplyBatchAsync(GrantDatabase db, CleanupBatch batch, System.Data.IsolationLevel isolation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(isolation, ct);
            try
            {
                if (revisions != null && !await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS(SELECT FROM backend_auth.deployment
                        WHERE generation = {revisions.Generation} AND accepted = {revisions.Accepted} AND pending IS NULL FOR SHARE) AS "Value"
                    """).SingleAsync(ct))
                    throw new InvalidOperationException("Retired cleanup worker.");
                var removed = await batch.RunAsync(db, ct);
                await tx.CommitAsync(ct);
                return removed;
            }
            catch (PostgresException ex) when (attempt == 0 && ex.SqlState == PostgresErrorCodes.SerializationFailure)
            {
                // A concurrent batch committed after our snapshot. PostgreSQL
                // aborted this transaction, so take one fresh snapshot.
                await tx.RollbackAsync(ct);
            }
        }
    }
}

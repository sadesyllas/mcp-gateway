using System.Data;
using System.Data.Common;
using MCPGateway.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace MCPGateway.Grants;

// Acquire before migration and release after the workers and listener drain.
// Guard both stores at connection opening, including synchronous key ring
// access. Operations independent of PostgreSQL never enter this path.
internal sealed class DeploymentGuard(string connection, MappingRevisions revisions)
    : DbConnectionInterceptor, IHostedService, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private GrantDatabase? lease;
    private volatile bool stopped;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            lease = await DeploymentLease.AcquireAsync(connection, false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Deployment lock unavailable.");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (stopped)
            return;
        await gate.WaitAsync(cancellationToken);
        try
        {
            stopped = true;
            await ReleaseAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        gate.Dispose();
    }

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await CheckAsync(cancellationToken);
        return result;
    }

    private async Task ReleaseAsync()
    {
        var old = lease;
        lease = null;
        if (old != null)
            await old.DisposeAsync();
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        if (stopped)
            throw new GrantStoreException();
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(2), ct))
            throw new TimeoutException();
        try
        {
            if (stopped)
                throw new GrantStoreException();
            if (lease != null && lease.Database.GetDbConnection().State == ConnectionState.Open)
            {
                try
                {
                    await Deployment.RequireAsync(lease, revisions, ct);
                    return;
                }
                catch (DbException) when (!ct.IsCancellationRequested && lease.Database.GetDbConnection().State != ConnectionState.Open)
                {
                    // A broken session lost its advisory lock. No application
                    // command has been issued on the requested connection yet.
                }
            }
            if (lease != null)
            {
                // Discard only this replica's stale idle connectors. Active
                // transactions may finish and will close on return to the pool.
                using var pool = new NpgsqlConnection(connection);
                NpgsqlConnection.ClearPool(pool);
                await ReleaseAsync();
            }
            lease = await DeploymentLease.AcquireAsync(connection, false, ct);
            await Deployment.RequireAsync(lease, revisions, ct);
        }
        catch (GrantStoreException)
        {
            // An obsolete host must not hold up the actual publisher.
            await ReleaseAsync();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
}

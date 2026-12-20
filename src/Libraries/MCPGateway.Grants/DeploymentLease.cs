using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MCPGateway.Grants;

// One dedicated, unpooled PostgreSQL session per host or maintenance process.
// A pool reset must never silently release a fleet or publication lock.
internal static class DeploymentLease
{
    internal static async Task<GrantDatabase> AcquireAsync(string connection, bool exclusive, CancellationToken ct)
    {
        var settings = new NpgsqlConnectionStringBuilder(connection) { Pooling = false };
        var db = new GrantDatabase(GrantDatabase.Options(settings.ConnectionString));
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("SET lock_timeout = '2s'", ct);
            if (!await db.Database.SqlQueryRaw<bool>(exclusive
                ? """SELECT pg_try_advisory_lock(112444) AND NOT pg_is_in_recovery() AS "Value" """
                : """SELECT pg_try_advisory_lock_shared(112444) AND NOT pg_is_in_recovery() AS "Value" """).SingleAsync(ct))
                throw new InvalidOperationException("Deployment not available.");
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }
}

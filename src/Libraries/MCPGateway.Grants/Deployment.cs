using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

// A pending target blocks all hosts until that same cutover has finished. The
// previous sealed mapping table remains intact across every interrupted batch.
internal sealed record Deployment(Guid Identity, Guid Generation, string? Accepted, string? Pending)
{
    internal static Task<Deployment> ReadAsync(GrantDatabase db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<Deployment>("""
            SELECT identity_id AS "Identity", generation AS "Generation", accepted AS "Accepted", pending AS "Pending"
            FROM backend_auth.deployment
            WHERE NOT pg_is_in_recovery() AND to_regclass('backend_auth.grants') IS NULL
              AND to_regclass('backend_auth.mappings') IS NULL
            """).SingleAsync(ct);
}

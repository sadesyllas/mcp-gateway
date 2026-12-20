using MCPGateway.Core;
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

    // Fence the caller's short transaction against publication until commit.
    internal static async Task RequireAsync(GrantDatabase db, MappingRevisions revisions, CancellationToken ct)
    {
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT FROM backend_auth.deployment
                WHERE generation = {revisions.Generation} AND accepted = {revisions.Accepted}
                    AND pending IS NULL AND NOT pg_is_in_recovery() FOR SHARE) AS "Value"
            """).SingleAsync(ct))
            throw new GrantStoreException();
    }
}

using MCPGateway.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

/// <summary>Offline PostgreSQL cutover. The caller must fence older writers and verify the designated primary.
/// Only aggregate counts and an opaque acknowledgement may leave the process.</summary>
public static class DatabaseMaintenance
{
    /// <summary>Pass null to preview in a read-only transaction. Apply requires that preview's acknowledgement.
    /// On interruption, repeat preview and apply with the same graph before restarting any host.</summary>
    public static async Task<(string Receipt, Dictionary<string, long> Counts)> RunAsync(PortalConfiguration graph,
        string connection, IDataProtectionProvider ring, string expected, string? acknowledgement, CancellationToken ct)
    {
        if (graph.Fingerprint.Length != 64 || graph.Fingerprint != expected)
            throw new InvalidOperationException("The graph differs from the intended deployment.");
        var preview = acknowledgement == null;
        await using var db = await DeploymentLease.AcquireAsync(connection, true, ct);
        await using var snapshot = preview ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct) : null;
        if (preview)
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var current = await Deployment.ReadAsync(db, ct);
        var target = new MappingRevisions(graph);
        // Include the effective secret-bound registration slots without emitting them
        // or making fresh random assignment revisions part of a preview.
        var receipt = PostgresGrantStore.Digest(new
        {
            expected,
            current.Identity,
            current.Generation,
            current.Accepted,
            Registrations = graph.RegistrationKeys.Order(StringComparer.Ordinal)
        });
        if (current.Accepted == null || current.Pending != null && current.Pending != receipt ||
            !preview && acknowledgement != receipt)
            throw new InvalidOperationException("Unverified database or stale publication.");
        var now = await db.NowAsync(TimeProvider.System, ct);
        await target.PlanAsync(db, current, ct, (ring, now));
        if (!preview)
        {
            // The marker commits before any mutation. A crash leaves startup closed,
            // even if the previous graph is restored or a batch partially succeeded.
            if (await db.Database.ExecuteSqlAsync($"""
                UPDATE backend_auth.deployment SET pending = {receipt}
                WHERE generation = {current.Generation} AND (pending IS NULL OR pending = {receipt})
                """, ct) != 1)
                throw new InvalidOperationException("Deployment changed.");
        }

        var (grants, permissions, selections) = await PostgresGrant.RetireAsync(db, ring, target, now, preview, ct);
        var counts = new Dictionary<string, long>
        {
            ["retiredGrants"] = grants,
            ["removedPermissions"] = permissions,
            ["removedSelections"] = selections
        };
        foreach (var batch in CleanupBatch.Retirement(graph, target, now)
            .Concat(CleanupBatch.Expired(now)).Concat(CleanupBatch.OAuth(graph, now, preview ? target : null)))
        {
            if (preview)
                counts.Add(batch.Name, await batch.CountAsync(db, ct));
            else
            {
                long total = 0;
                int changed;
                do
                {
                    changed = await batch.RunAsync(db, ct, offline: true);
                    total += changed;
                } while (changed == GrantCleanup.BatchSize);
                counts.Add(batch.Name, total);
            }
        }

        if (!preview)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (await Deployment.ReadAsync(db, ct) != current with { Pending = receipt })
                throw new InvalidOperationException("Deployment changed.");
            await target.PublishAsync(db, ct);
            await tx.CommitAsync(ct);
        }
        return (receipt, counts);
    }
}

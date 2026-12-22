using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

internal sealed partial class PostgresGrant
{
    // Offline only. Permissions and leases share the protected grant, so keyset
    // through live rows in primary-key order, never buffering a credential export.
    internal static async Task<(long Grants, long Permissions, long Preferences)> RetireAsync(GrantDatabase db,
        IDataProtectionProvider ring, MappingRevisions target, DateTimeOffset now, bool preview, CancellationToken ct)
    {
        long removed = 0, permissions = 0, selections = 0;
        var after = "";
        while (true)
        {
            await using var tx = preview ? null : await db.Database.BeginTransactionAsync(ct);
            const string page = """
                SELECT * FROM backend_auth.named_grants
                WHERE "Owner" > {0} AND "ExpiresAt" > {1}
                ORDER BY "Owner" LIMIT {2}
                """;
            var rows = await db.Grants.FromSqlRaw(preview ? page : page + " FOR UPDATE NOWAIT",
                after, now, GrantCleanup.BatchSize).ToArrayAsync(ct);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var protector = PostgresGrantStore.Protector(ring, row.Owner, row.Binding);
                var record = Decode<GrantRecord>(protector, "grant", row.Payload);
                if (record.StoredUntil != row.ExpiresAt)
                    throw new InvalidOperationException("Inconsistent grant deadline.");
                var purpose = PermissionPurpose(record);
                var clients = Decode<Dictionary<string, Permission>>(protector, purpose, row.Permissions);
                var slot = record.Connection == null || row.Revision == null
                    ? target.Resolve(row.Binding, row.Revision, clients.Values.Select(p => p.Revision))
                    : MappingRevisions.Slot(row.Binding, record.Connection);
                var name = record.Connection ?? (slot == null ? null : target.FixedName(slot));
                if (name != null ? !target.Reachable(row.Binding, name, record.Tenant) : slot != null && !target.Retains(slot))
                {
                    removed++;
                    permissions += clients.Count;
                    selections += record.Preferences?.Count ?? 0;
                    db.Grants.Remove(row);
                    continue;
                }

                row.Revision = slot;
                // Legacy records contain only administrator-configured names. Keep a
                // discovery hint through removal of the final fixed assignment.
                if (name != null && record.Connection == null)
                {
                    record = record with { Connection = name };
                    row.Directory = "legacy:" + name;
                    row.Payload = Encode(protector, "grant", record);
                }
                var retired = new HashSet<Guid>();
                if (record.Preferences is { } preferences && name != null)
                {
                    foreach (var id in preferences.Keys.Where(id => !target.Eligible(id, row.Binding, name)).ToArray())
                    {
                        retired.Add(id);
                        preferences.Remove(id);
                    }
                    selections += retired.Count;
                    if (retired.Count > 0)
                        row.Payload = Encode(protector, "grant", record);
                }
                var stale = clients.Where(p => !target.Approved(p.Value.Revision, p.Value.Client) ||
                    target.PrefixChanged(p.Value.Revision, name) || retired.Contains(p.Value.Revision)).ToArray();
                if (stale.Length == 0)
                    continue;
                permissions += stale.Length;
                if (!preview)
                {
                    foreach (var client in stale)
                        clients.Remove(client.Key);
                    SaveWithdrawal(protector, row, record, clients);
                }
            }

            if (tx != null)
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            db.ChangeTracker.Clear();
            if (rows.Length < GrantCleanup.BatchSize)
                return (removed, permissions, selections);
            after = rows[^1].Owner;
        }
    }
}

using MCPGateway.Configuration;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MCPGateway.Grants;

// All SQL fragments are fixed by the adapter. Values from the graph and clock are parameters.
// The offline planner reuses these predicates, projecting the earlier deletions for dependents.
internal sealed record CleanupBatch(string Name, string Table, string Eligible, string Due,
    Func<object[]> Parameters)
{
    internal static IEnumerable<CleanupBatch> Expired(DateTimeOffset now)
    {
        foreach (var table in new[] { "logins", "named_grants", "continuations" })
            yield return Expiring(table, "backend_auth." + table, now);
        yield return new("claims", "backend_auth.registrations", """r."Payload" IS NULL AND r."Started" < @limit""",
            """r."Started" + interval '1 minute'""", () => [new NpgsqlParameter("limit", now.AddMinutes(-1))]);
    }

    private static CleanupBatch Expiring(string name, string table, DateTimeOffset now) =>
        new(name, table, """r."ExpiresAt" <= @now""", """r."ExpiresAt" """, () => [new NpgsqlParameter("now", now)]);

    internal static IEnumerable<CleanupBatch> OAuth(PortalConfiguration graph, DateTimeOffset now, bool preview = false)
    {
        yield return Expiring("interactions", "\"Interactions\"", now);
        var age = graph.OpenIddictRetention;
        var cutoff = age > now - DateTimeOffset.MinValue ? DateTimeOffset.MinValue : now - age;
        object[] TokenParameters() => [new NpgsqlParameter("cutoff", cutoff), new NpgsqlParameter("now", now)];

        // A redeemed code is replay evidence for its entire live family. Never delete
        // it during exchange or while another valid member could still be revoked.
        static string Tokens(string alias) => $$"""
            {{alias}}."CreationDate" <= @cutoff
            AND ({{alias}}."ExpirationDate" <= @now OR {{alias}}."Status" IN ('revoked','rejected'))
            AND ({{alias}}."Status" <> 'redeemed' OR NOT EXISTS (
                SELECT FROM "OpenIddictTokens" sibling
                WHERE sibling."AuthorizationId" = {{alias}}."AuthorizationId" AND sibling."Status" = 'valid'
                AND (sibling."ExpirationDate" IS NULL OR sibling."ExpirationDate" > @now)))
            """;

        yield return new("tokens", "\"OpenIddictTokens\"", Tokens("r"), """r."CreationDate" """, TokenParameters);

        string Survives(string condition) => preview ? $" AND ({condition}) IS NOT TRUE" : "";
        string Authorizations(string alias) => $$"""
            {{alias}}."CreationDate" <= @cutoff AND NOT EXISTS (
                SELECT FROM "OpenIddictTokens" t WHERE t."AuthorizationId" = {{alias}}."Id"{{Survives(Tokens("t"))}})
            """;

        yield return new("authorizations", "\"OpenIddictAuthorizations\"", Authorizations("r"), """r."CreationDate" """,
            preview ? TokenParameters : () => [new NpgsqlParameter("cutoff", cutoff)]);
        yield return new("applications", "\"OpenIddictApplications\"", $$"""
            r."ClientId" <> ALL(@clients)
            AND NOT EXISTS (SELECT FROM "OpenIddictTokens" c WHERE c."ApplicationId" = r."Id"{{Survives(Tokens("c"))}})
            AND NOT EXISTS (SELECT FROM "OpenIddictAuthorizations" a WHERE a."ApplicationId" = r."Id"{{Survives(Authorizations("a"))}})
            """, "NULL::timestamptz", () =>
            [new NpgsqlParameter("clients", graph.ClientIds), .. preview ? TokenParameters() : Array.Empty<object>()]);
    }

#pragma warning disable EF1002 // Only the fixed table names and predicates above enter SQL.
    internal Task<long> CountAsync(GrantDatabase db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<long>($"""SELECT count(*) AS "Value" FROM {Table} r WHERE {Eligible}""",
            Parameters()).SingleAsync(ct);

    // Every selected tuple remains locked through this single statement. The target
    // must still match its locked physical version and predicate, even after waits.
    internal Task<int> RunAsync(GrantDatabase db, CancellationToken ct, bool offline = false) =>
        db.Database.ExecuteSqlRawAsync($"""
            WITH batch AS MATERIALIZED (
                SELECT r.ctid FROM {Table} r WHERE {Eligible}
                ORDER BY {Due} LIMIT {GrantCleanup.BatchSize} FOR UPDATE {(offline ? "NOWAIT" : "SKIP LOCKED")})
            DELETE FROM {Table} r WHERE r.ctid IN (SELECT ctid FROM batch) AND ({Eligible})
            """, Parameters(), ct);

    internal async Task<double?> LagAsync(GrantDatabase db, DateTimeOffset now, CancellationToken ct)
    {
        var oldest = await db.Database.SqlQueryRaw<DateTimeOffset?>($"""
            SELECT coalesce({Due}, clock_timestamp()) AS "Value" FROM {Table} r WHERE {Eligible} ORDER BY {Due} LIMIT 1
            """, Parameters()).SingleOrDefaultAsync(ct);
        return oldest.HasValue ? Math.Max(0, (now - oldest.Value).TotalSeconds) : null;
    }
#pragma warning restore EF1002
}

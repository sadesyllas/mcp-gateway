using MCPGateway.Configuration;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MCPGateway.Grants;

// All SQL fragments are fixed by the adapter. Values from the graph and clock are parameters.
// The offline planner reuses these predicates, projecting the earlier deletions for dependents.
internal sealed record CleanupBatch(string Name, string Table, string Eligible, string Due,
    Func<object[]> Parameters, bool Revoke = false)
{
    internal static IEnumerable<CleanupBatch> Expired(DateTimeOffset now)
    {
        foreach (var table in new[] { "logins", "named_grants", "continuations" })
            yield return Expiring(table, "backend_auth." + table, now);
        yield return new("claims", "backend_auth.registrations", """r."Payload" IS NULL AND r."Started" < @limit""",
            """r."Started" + @window""", () =>
            [new NpgsqlParameter("limit", now - PostgresRegistrations.ClaimWindow), new NpgsqlParameter("window", PostgresRegistrations.ClaimWindow)]);
    }

    private static CleanupBatch Expiring(string name, string table, DateTimeOffset now) =>
        new(name, table, """r."ExpiresAt" <= @now""", """r."ExpiresAt" """, () => [new NpgsqlParameter("now", now)]);

    private static string Retired(string alias) =>
        $"""(length({alias}."Subject") = 65 AND split_part({alias}."Subject", '.', 1) <> ALL(@sessions))""";

    internal static IEnumerable<CleanupBatch> Retirement(PortalConfiguration graph, MappingRevisions target, DateTimeOffset now)
    {
        foreach (var (name, table, retained) in new[]
        {
            ("obsoleteLogins", "backend_auth.logins", target.Wizards),
            ("obsoleteContinuations", "backend_auth.continuations", target.Assignments),
            ("obsoleteInteractions", "\"Interactions\"", target.Wizards)
        })
            yield return new(name, table, """r."Revision" <> ALL(@retained) AND r."Revision" IS NOT NULL AND r."ExpiresAt" > @now""",
                """r."Revision" """, () => [new NpgsqlParameter("retained", retained), new NpgsqlParameter("now", now)]);
        yield return new("obsoleteRegistrations", "backend_auth.registrations", """
            r."Id" <> ALL(@keys) AND (r."Payload" IS NOT NULL OR r."Started" >= @limit)
            """, """r."Id" """, () =>
            [new NpgsqlParameter("keys", graph.RegistrationKeys.ToArray()), new NpgsqlParameter("limit", now - PostgresRegistrations.ClaimWindow)]);

        foreach (var (name, table) in new[]
        {
            ("retiredSessions", "\"OpenIddictAuthorizations\""),
            ("retiredTokens", "\"OpenIddictTokens\"")
        })
            yield return new(name, table, $"""r."Status" = 'valid' AND {Retired("r")}""", """r."Id" """,
                () => [new NpgsqlParameter("sessions", target.Sessions)], true);
    }

    internal static IEnumerable<CleanupBatch> OAuth(PortalConfiguration graph, DateTimeOffset now, MappingRevisions? projection = null)
    {
        yield return Expiring("interactions", "\"Interactions\"", now);
        var age = graph.OpenIddictRetention;
        var cutoff = age > now - DateTimeOffset.MinValue ? DateTimeOffset.MinValue : now - age;
        var preview = projection != null;
        object[] TokenParameters() => projection == null
            ? [new NpgsqlParameter("cutoff", cutoff), new NpgsqlParameter("now", now)]
            : [new NpgsqlParameter("cutoff", cutoff), new NpgsqlParameter("now", now), new NpgsqlParameter("sessions", projection.Sessions)];

        // A redeemed code is replay evidence for its entire live family. Never delete
        // it during exchange or while another valid member could still be revoked.
        string Tokens(string alias) => $$"""
            {{alias}}."CreationDate" <= @cutoff
            AND ({{alias}}."ExpirationDate" <= @now OR {{alias}}."Status" IN ('revoked','rejected')
                {{(preview ? $"OR ({alias}.\"Status\" = 'valid' AND {Retired(alias)})" : "")}})
            AND ({{alias}}."Status" <> 'redeemed' OR NOT EXISTS (
                SELECT FROM "OpenIddictTokens" sibling
                WHERE sibling."AuthorizationId" = {{alias}}."AuthorizationId" AND sibling."Status" = 'valid'
                {{(preview ? $"AND ({Retired("sibling")}) IS NOT TRUE" : "")}}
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
            {(Revoke ? $"UPDATE {Table} r SET \"Status\" = 'revoked', \"ConcurrencyToken\" = gen_random_uuid()::text" : $"DELETE FROM {Table} r")}
            WHERE r.ctid IN (SELECT ctid FROM batch) AND ({Eligible})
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

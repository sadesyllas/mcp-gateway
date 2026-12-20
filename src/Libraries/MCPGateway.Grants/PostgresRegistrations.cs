using System.Text.Json;
using MCPGateway.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

internal sealed class PostgresRegistrations(DbContextOptions<GrantDatabase> options, IDataProtectionProvider protection)
    : IBackendRegistrationStore
{
    internal static readonly TimeSpan ClaimWindow = TimeSpan.FromMinutes(1);

    private static IDataProtector Protector(IDataProtectionProvider protection, string key, Guid generation) =>
        protection.CreateProtector("backend-registration-v2", key, generation.ToString("N"));

    public async Task<BackendRegistration?> ReadAsync(string key, CancellationToken ct)
    {
        await using var db = new GrantDatabase(options);
        return await ReadAsync(db, protection, key, ct);
    }

    internal static async Task<BackendRegistration?> ReadAsync(GrantDatabase db, IDataProtectionProvider protection,
        string key, CancellationToken ct)
    {
        // Grant mutations hold this shared lock until commit. Discovery uses a standalone statement.
        var row = await db.Set<GrantDatabase.Registration>().FromSql($"""
            SELECT * FROM backend_auth.registrations WHERE "Id" = {key} FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        return row?.Payload == null ? null : JsonSerializer.Deserialize<BackendRegistration>(
            Protector(protection, key, row.Claim).Unprotect(row.Payload)) ?? throw new GrantStoreException();
    }

    public async Task<BackendRegistration> GetOrRegisterAsync(string key, string binding, Guid? observed,
        Func<CancellationToken, Task<string>> register, CancellationToken ct)
    {
        var claim = Guid.NewGuid();
        await using var db = new GrantDatabase(options);
        var current = await ReadAsync(db, protection, key, ct);
        if (current?.Binding == binding)
            return current;
        if (current?.Generation != observed)
            throw new GrantStoreException();

        // Never allow late discovery to overwrite another completed registration. After an
        // ambiguous POST only a new explicit connection can take over, after one minute.
        var acquired = observed is { } generation
            ? await db.Database.ExecuteSqlAsync($"""
                UPDATE backend_auth.registrations SET "Claim" = {claim}, "Started" = clock_timestamp(), "Payload" = NULL
                WHERE "Id" = {key} AND "Claim" = {generation} AND "Payload" IS NOT NULL
                """, ct)
            : await db.Database.ExecuteSqlAsync($"""
                INSERT INTO backend_auth.registrations ("Id", "Claim", "Started")
                VALUES ({key}, {claim}, clock_timestamp())
                ON CONFLICT ("Id") DO UPDATE SET "Claim" = {claim}, "Started" = clock_timestamp()
                WHERE registrations."Payload" IS NULL AND registrations."Started" < clock_timestamp() - {ClaimWindow}
                """, ct);
        if (acquired != 1)
            throw new GrantStoreException();
        var registration = new BackendRegistration(key, claim, binding, await register(ct));
        var payload = Protector(protection, key, claim).Protect(JsonSerializer.Serialize(registration));
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE backend_auth.registrations SET "Payload" = {payload}
            WHERE "Id" = {key} AND "Claim" = {claim} AND "Payload" IS NULL
            """, ct) != 1)
            throw new GrantStoreException();
        return registration;
    }
}

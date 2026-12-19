using MCPKoskino.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPKoskino.Grants;

internal sealed class PostgresRegistrations(DbContextOptions<GrantDatabase> options, IDataProtectionProvider protection)
    : IBackendRegistrationStore
{
    public async Task<string> ReadAsync(string binding, CancellationToken ct)
    {
        var key = PostgresGrantStore.Digest(binding);
        await using var db = new GrantDatabase(options);
        var row = await db.Set<GrantDatabase.Registration>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == key, ct);
        return protection.CreateProtector("backend-registration-v1", key)
            .Unprotect(row?.Payload ?? throw new GrantStoreException());
    }

    public async Task<string> GetOrRegisterAsync(string binding, Func<CancellationToken, Task<string>> register,
        CancellationToken ct)
    {
        var key = PostgresGrantStore.Digest(binding);
        var protector = protection.CreateProtector("backend-registration-v1", key);
        var claim = Guid.NewGuid();
        await using var db = new GrantDatabase(options);
        // A short claim handles concurrent first visits. A crashed writer cannot overwrite its successor.
        var acquired = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO backend_auth.registrations ("Id", "Claim", "Started")
            VALUES ({key}, {claim}, clock_timestamp())
            ON CONFLICT ("Id") DO UPDATE SET "Claim" = {claim}, "Started" = clock_timestamp()
            WHERE registrations."Payload" IS NULL AND registrations."Started" < clock_timestamp() - interval '1 minute'
            """, ct);
        if (acquired == 0)
            return await ReadAsync(binding, ct);
        var id = await register(ct);
        var payload = protector.Protect(id);
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE backend_auth.registrations SET "Payload" = {payload}
            WHERE "Id" = {key} AND "Claim" = {claim} AND "Payload" IS NULL
            """, ct) != 1)
            throw new GrantStoreException();
        return id;
    }
}

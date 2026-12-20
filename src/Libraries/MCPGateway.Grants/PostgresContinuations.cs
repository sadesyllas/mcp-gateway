using System.Security.Cryptography;
using MCPGateway.Core;
using MCPGateway.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

internal sealed class PostgresContinuations(DbContextOptions<GrantDatabase> options, IDataProtectionProvider protection,
    TimeProvider time) : IContinuationStore
{
    private IDataProtector Scope(string binding, string id) =>
        protection.CreateProtector("tool-interaction-v1", binding, id);

    public async Task<string> SaveAsync(string binding, byte[] payload, DateTimeOffset expires, CancellationToken ct, string? revision = null)
    {
        using var operation = PortalTelemetry.Begin(Operation.ContinuationStore);
        await using var db = new GrantDatabase(options);
        var now = await db.NowAsync(time, ct);
        if (expires <= now)
            throw new InvalidDataException();
        var handle = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var id = PostgresGrantStore.Digest(handle);
        db.Continuations.Add(new()
        {
            Id = id,
            Revision = revision,
            Payload = Scope(binding, id).Protect(payload),
            ExpiresAt = expires
        });
        await db.SaveChangesAsync(ct);
        operation?.Complete(Outcome.Success);
        return handle;
    }

    public async Task<byte[]> TakeAsync(string binding, string handle, CancellationToken ct)
    {
        using var operation = PortalTelemetry.Begin(Operation.ContinuationStore);
        if (handle.Length != 43)
            throw new InvalidDataException();
        await using var db = new GrantDatabase(options);
        var id = PostgresGrantStore.Digest(handle);
        var pending = db.Continuations.Where(row => row.Id == id);
        var item = await pending.AsNoTracking().SingleAsync(ct);
        var payload = Scope(binding, id).Unprotect(item.Payload);
        // Only the winner of the committed deletion may dispatch. A lost
        // acknowledgement also ends the attempt without issuing a tool call.
        if (await pending.ExecuteDeleteAsync(ct) != 1 || item.ExpiresAt <= await db.NowAsync(time, ct))
            throw new InvalidDataException();
        operation?.Complete(Outcome.Success);
        return payload;
    }
}

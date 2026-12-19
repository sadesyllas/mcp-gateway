using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using StackExchange.Redis;
using static MCPKoskino.Redis.RedisGrantStore;

namespace MCPKoskino.Redis;

// One hash holds separately protected grant, client approvals and transient operations.
// Key expiry and DEL fence every writer, including a callback already exchanging its code.
// Only credential writes can move the key deadline. Transactions have shorter field TTLs.
internal sealed class RedisGrant(IDatabase db, TimeProvider time, BackendDefinition backend, RedisKey key,
    IDataProtector protector, CallerContext caller) : IBackendGrant
{
    private const string Grant = "grant";
    private readonly string consent = "client:" + Digest(caller.ClientKey);
    private sealed record Login(string Verifier, DateTimeOffset End);

    private RedisValue Protect<T>(string field, T value) =>
        protector.CreateProtector(field).Protect(JsonSerializer.SerializeToUtf8Bytes(value));

    private T Unprotect<T>(string field, RedisValue value) =>
        JsonSerializer.Deserialize<T>(protector.CreateProtector(field).Unprotect((byte[])value!))
            ?? throw new CryptographicException();

    private string Transaction(string browser, string state) => "login:" + Digest(new { caller.ClientKey, browser, state });

    public Task<string> BeginAsync(string browser, string verifier, CancellationToken ct) => Run(async () =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(browser);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifier);
        var end = GrantRecord.Min(time.GetUtcNow().AddMinutes(10), caller.ExpiresAt);
        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var field = Transaction(browser, state);
        if (!await Change("""
            return redis.call('HSETEX', KEYS[1], 'FNX', 'PXAT', ARGV[1], 'FIELDS', 1, ARGV[2], ARGV[3])
            """, end, field, Protect(field, new Login(verifier, end))))
            throw new GrantStoreException();
        return state;
    }, ct);

    public Task<IGrantTransaction?> TakeAsync(string browser, string state, CancellationToken ct) =>
        Run<IGrantTransaction?>(async () =>
        {
            var field = Transaction(browser, state);
            var original = await db.HashGetAsync(key, field, CommandFlags.DemandMaster);
            if (original.IsNull)
                return null;
            var login = Unprotect<Login>(field, original);
            // Preserve a shorter existing key deadline while the code exchange is in flight.
            if (await db.KeyExpireTimeAsync(key, CommandFlags.DemandMaster) is { } deadline)
                login = login with { End = GrantRecord.Min(login.End, deadline) };
            if (login.End <= time.GetUtcNow())
                return null;
            // Keep the remaining TTL and a unique commit condition, never a reusable verifier.
            var claim = RandomNumberGenerator.GetBytes(32);
            if (!await Change("""
                if redis.call('HGET', KEYS[1], ARGV[2]) ~= ARGV[3] then return 0 end
                redis.call('HDEL', KEYS[1], ARGV[2])
                return redis.call('HSETEX', KEYS[1], 'PXAT', ARGV[1], 'FIELDS', 1, ARGV[4], ARGV[5])
                """, login.End, field, original, "claim:" + field, claim))
                return null;
            return new TransactionClaim(this, login, "claim:" + field, claim);
        }, ct);

    private sealed class TransactionClaim(RedisGrant owner, Login login, string field, byte[] claim) : IGrantTransaction
    {
        public string Verifier() => login.Verifier;

        public Task<bool> CommitAsync(BackendTokens tokens, ImmutableArray<string> grantedScopes, string? account,
            CancellationToken ct) => owner.Run(() => owner.Commit(login.End, field, claim, tokens, grantedScopes, account), ct);
    }

    private async Task<bool> Commit(DateTimeOffset end, string field, byte[] claim, BackendTokens tokens,
        ImmutableArray<string> scopes, string? account)
    {
        var now = time.GetUtcNow();
        if (end <= now || GrantRecord.Write(now, backend.Options, tokens, scopes, account) is not { } record)
            return false;
        return await Change(CredentialWrite + """
            if redis.call('HGET', KEYS[1], ARGV[2]) ~= ARGV[3] then return 0 end
            redis.call('DEL', KEYS[1])
            redis.call('HSET', KEYS[1], 'grant', ARGV[4], ARGV[5], ARGV[6])
            return redis.call('PEXPIREAT', KEYS[1], ARGV[1])
            """, record.StoredUntil, field, claim, Protect(Grant, record), consent, Protect(consent, record.Generation));
    }

    private async Task<(GrantRecord? Record, RedisValue Raw, bool Approved)> Current()
    {
        var fields = await db.HashGetAsync(key, [Grant, consent], CommandFlags.DemandMaster);
        if (fields[0].IsNull)
            return default;
        var record = Unprotect<GrantRecord>(Grant, fields[0]);
        if (time.GetUtcNow() >= record.StoredUntil)
            return default;
        var approved = !fields[1].IsNull && Unprotect<Guid>(consent, fields[1]) == record.Generation;
        return (record, fields[0], approved);
    }

    public Task<GrantSnapshot?> ReadAsync(CancellationToken ct) => Run(async () =>
    {
        var current = await Current();
        return current.Record?.Snapshot(current.Approved);
    }, ct);

    public Task<bool> ApproveAsync(Guid generation, CancellationToken ct) => Run(async () =>
    {
        var current = await Current();
        if (current.Record?.Generation != generation)
            return false;
        return await Change("""
            if redis.call('HGET', KEYS[1], 'grant') ~= ARGV[2] then return 0 end
            redis.call('HSET', KEYS[1], ARGV[3], ARGV[4])
            return 1
            """, current.Record.StoredUntil, current.Raw, consent, Protect(consent, generation));
    }, ct);

    public Task<bool> UpdateAsync(Guid version, BackendTokens tokens, CancellationToken ct) => Run(async () =>
    {
        var current = await Current();
        if (!current.Approved || current.Record is not { } prior || prior.Version != version ||
            GrantRecord.Write(time.GetUtcNow(), backend.Options, tokens, prior.Scopes, prior.Account, prior) is not { } next)
            return false;
        return await Change(CredentialWrite + """
            if redis.call('HGET', KEYS[1], 'grant') ~= ARGV[2] then return 0 end
            redis.call('HSET', KEYS[1], 'grant', ARGV[3])
            return redis.call('PEXPIREAT', KEYS[1], ARGV[1])
            """, next.StoredUntil, current.Raw, Protect(Grant, next));
    }, ct);

    public Task<bool> RemoveAsync(Guid? generation, CancellationToken ct) => Run(async () =>
    {
        var current = await Current();
        if (current.Record?.Generation != generation)
            return false;
        return await Change("""
            if (redis.call('HGET', KEYS[1], 'grant') or '') ~= ARGV[2] then return 0 end
            return redis.call('DEL', KEYS[1])
            """, caller.ExpiresAt, current.Raw.IsNull ? RedisValue.EmptyString : current.Raw);
    }, ct);

    // Check server time within the same atomic operation. A queued write must never install
    // an already expired credential, even when the calling replica's clock is behind.
    private const string CheckExpiry = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        if tonumber(ARGV[1]) <= now or tonumber(ARGV[#ARGV]) <= now then return 0 end

        """;

    // Redis scripts do not roll back earlier writes on a command error. Check both ACLs
    // before replacing a grant so a denied expiry cannot leave an unbounded credential.
    private const string CredentialWrite = """
        if not redis.acl_check_cmd('HSET', KEYS[1], 'grant', '') or
           not redis.acl_check_cmd('PEXPIREAT', KEYS[1], ARGV[1]) then
          return redis.error_reply('grant ACL')
        end

        """;

    private async Task<bool> Change(string script, DateTimeOffset end, params RedisValue[] args) =>
        (long)await db.ScriptEvaluateAsync(CheckExpiry + script, [key], [end.ToUnixTimeMilliseconds(), .. args, caller.ExpiresAt.ToUnixTimeMilliseconds()],
            CommandFlags.DemandMaster) == 1;

    private async Task<T> Run<T>(Func<Task<T>> action, CancellationToken ct)
    {
        using var scope = PortalTelemetry.Begin(Operation.Redis, backend: backend);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (caller.ExpiresAt <= time.GetUtcNow())
                throw new GrantStoreException();
            var value = await action().WaitAsync(ct);
            scope?.Complete(value is false or null ? Outcome.Rejected : Outcome.Success);
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            scope?.Complete(Outcome.Cancelled);
            throw;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or CryptographicException or JsonException
            or ObjectDisposedException or GrantStoreException)
        {
            scope?.Complete(Outcome.Unavailable);
            throw new GrantStoreException();
        }
    }
}

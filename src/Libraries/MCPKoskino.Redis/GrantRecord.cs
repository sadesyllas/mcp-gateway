using System.Collections.Immutable;
using MCPKoskino.Configuration;
using MCPKoskino.Core;

namespace MCPKoskino.Redis;

// Serialized only inside the protected payload. Keep both deadlines so even a restored key
// with an incorrect Redis expiry cannot outlive the last successful credential write.
internal sealed record GrantRecord(Guid Generation, Guid Version, DateTimeOffset AuthorizedAt,
    DateTimeOffset Deadline, DateTimeOffset StoredUntil, ImmutableArray<string> Scopes, string? Account,
    string Access, DateTimeOffset AccessExpiresAt, string? Refresh, DateTimeOffset? GrantExpiresAt)
{
    internal static GrantRecord? Write(DateTimeOffset now, BackendDefinition.Settings settings, BackendTokens tokens,
        ImmutableArray<string> scopes, string? account, GrantRecord? previous = null)
    {
        if (tokens.ExpiresAt <= now || string.IsNullOrWhiteSpace(tokens.Access()) ||
            tokens.Refresh() is { } refresh && string.IsNullOrWhiteSpace(refresh))
            return null;

        var deadline = previous?.Deadline ?? Until(now, settings.MaxSessionTime);
        var expires = tokens.GrantExpiresAt ?? previous?.GrantExpiresAt;
        var end = Min(Until(now, settings.StorageTtl), deadline);
        if (expires is { } provider)
            end = Min(end, provider);
        if (tokens.Refresh() is null)
            end = Min(end, tokens.ExpiresAt);
        // Redis rounds absolute expirations to milliseconds. Never round a short lifetime up.
        end = DateTimeOffset.FromUnixTimeMilliseconds(end.ToUnixTimeMilliseconds());
        if (end <= now)
            return null;
        return new(previous?.Generation ?? Guid.NewGuid(), Guid.NewGuid(), previous?.AuthorizedAt ?? now,
            deadline, end, scopes, account, tokens.Access(), tokens.ExpiresAt, tokens.Refresh(), expires);
    }

    private static DateTimeOffset Until(DateTimeOffset start, TimeSpan span) =>
        span > DateTimeOffset.MaxValue - start ? DateTimeOffset.MaxValue : start + span;

    internal static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;

    internal GrantSnapshot Snapshot(bool approved) =>
        new(Generation, Version, AuthorizedAt, Deadline, StoredUntil, AccessExpiresAt, GrantExpiresAt, Scopes, Account,
            approved ? new BackendTokens(Access, AccessExpiresAt, Refresh, GrantExpiresAt) : null);

    public override string ToString() => "[protected grant]";
}

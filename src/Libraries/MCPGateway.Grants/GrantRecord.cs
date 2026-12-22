using System.Collections.Immutable;
using MCPGateway.Configuration;
using MCPGateway.Core;

namespace MCPGateway.Grants;

// Serialized only inside the protected payload. Keep both deadlines so even a restored key
// with an incorrect database expiry cannot outlive the last successful credential write.
internal sealed record GrantRecord(Guid Generation, Guid Version, DateTimeOffset AuthorizedAt,
    DateTimeOffset Deadline, DateTimeOffset StoredUntil, ImmutableArray<string> Scopes, string? Account,
    string Access, DateTimeOffset AccessExpiresAt, string? Refresh, DateTimeOffset? GrantExpiresAt, GrantRecord.Lease? RefreshLease = null,
    DateTimeOffset? WrittenAt = null, BackendRegistration? Registration = null, string? Connection = null,
    bool Created = false, Dictionary<Guid, Guid>? Preferences = null, Guid? Tenant = null)
{
    internal sealed record Lease(Guid Fence, Guid Approval, DateTimeOffset End, bool Dispatched);

    internal static GrantRecord? Write(DateTimeOffset now, BackendDefinition.Settings settings, BackendTokens tokens,
        ImmutableArray<string> scopes, string? account, GrantRecord? previous = null)
    {
        if (previous != null && previous.Registration != tokens.Registration ||
            tokens.ExpiresAt <= now || string.IsNullOrWhiteSpace(tokens.Access()) ||
            tokens.Refresh() is { } refresh && string.IsNullOrWhiteSpace(refresh))
            return null;

        var deadline = previous?.Deadline ?? Until(now, settings.MaxSessionTime);
        var expires = tokens.GrantExpiresAt ?? previous?.GrantExpiresAt;
        var end = Min(Until(now, settings.StorageTtl), deadline);
        if (expires is { } provider)
            end = Min(end, provider);
        if (tokens.Refresh() is null)
            end = Min(end, tokens.ExpiresAt);
        // Store the same microsecond boundary in the payload and PostgreSQL.
        end = Truncate(end);
        if (end <= now)
            return null;
        return new(previous?.Generation ?? Guid.NewGuid(), Guid.NewGuid(), previous?.AuthorizedAt ?? now,
            deadline, end, scopes, account, tokens.Access(), tokens.ExpiresAt, tokens.Refresh(), expires, WrittenAt: now,
            Registration: tokens.Registration, Connection: previous?.Connection, Created: previous?.Created ?? false,
            Preferences: previous?.Preferences, Tenant: previous?.Tenant);
    }

    internal static DateTimeOffset Truncate(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

    private static DateTimeOffset Until(DateTimeOffset start, TimeSpan span) =>
        span > DateTimeOffset.MaxValue - start ? DateTimeOffset.MaxValue : start + span;

    internal static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;

    internal GrantSnapshot Snapshot(Guid? approval, DateTimeOffset observedAt) =>
        new(Generation, Version, AuthorizedAt, Deadline, StoredUntil, AccessExpiresAt, GrantExpiresAt, Scopes, Account,
            approval.HasValue ? Credentials() : null, observedAt, WrittenAt ?? AuthorizedAt, RefreshLease?.End, approval, Registration?.DiscoveredIssuer());

    internal BackendTokens Credentials() => new(Access, AccessExpiresAt, Refresh, GrantExpiresAt, Registration);

    public override string ToString() => "[protected grant]";
}

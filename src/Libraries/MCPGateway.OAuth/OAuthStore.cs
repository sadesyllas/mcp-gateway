using System.Data.Common;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using OpenIddict.Abstractions;

namespace MCPGateway.OAuth;

internal sealed class OAuthStore(DbContextOptions<OAuthStore> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<Interaction> Interactions => Set<Interaction>();

    // After OpenIddict validates a code, acquire the same authorization row logout
    // updates first. A winning logout fails this predicate on wake. A winning
    // redemption makes its new reference visible to logout's next statement.
    internal Task<bool> GuardAuthorizationAsync(string authorization, CancellationToken ct) =>
        Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT FROM "OpenIddictAuthorizations"
                WHERE "Id" = {authorization} AND "Status" = {OpenIddictConstants.Statuses.Valid}
                FOR SHARE
            ) AS "Value"
            """).SingleAsync(ct);

    // OIDC and EF can wrap database errors. A missing or expired interaction returns
    // no row and must remain distinct from an unavailable store.
    internal static bool IsUnavailable(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is MCPGateway.Core.GrantStoreException or DbException or DbUpdateException or TimeoutException or OperationCanceledException)
                return true;
        return false;
    }

    internal sealed class Interaction
    {
        public required string Id { get; set; }
        public required DateTimeOffset ExpiresAt { get; set; }
        public string? Revision { get; init; }
        public required string Payload { get; set; }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.UseOpenIddict();
        builder.Entity<Interaction>().HasIndex(row => row.ExpiresAt);
        builder.Entity<Interaction>().HasIndex(row => row.Revision);
    }

    // Schema generation does not require credentials or a running portal.
    internal sealed class Factory : IDesignTimeDbContextFactory<OAuthStore>
    {
        public OAuthStore CreateDbContext(string[] args) =>
            new(new DbContextOptionsBuilder<OAuthStore>().UseNpgsql().Options);
    }
}

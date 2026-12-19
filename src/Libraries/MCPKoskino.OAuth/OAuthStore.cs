using System.Data.Common;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MCPKoskino.OAuth;

internal sealed class OAuthStore(DbContextOptions<OAuthStore> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<Interaction> Interactions => Set<Interaction>();

    // OIDC and EF can wrap database errors. A missing or expired interaction returns
    // no row and must remain distinct from an unavailable store.
    internal static bool IsUnavailable(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is DbException or DbUpdateException or TimeoutException or OperationCanceledException)
                return true;
        return false;
    }

    internal sealed class Interaction
    {
        public required string Id { get; set; }
        public required DateTimeOffset ExpiresAt { get; set; }
        public required string Payload { get; set; }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.UseOpenIddict();
        builder.Entity<Interaction>().HasIndex(row => row.ExpiresAt);
    }

    // Schema generation does not require credentials or a running portal.
    internal sealed class Factory : IDesignTimeDbContextFactory<OAuthStore>
    {
        public OAuthStore CreateDbContext(string[] args) =>
            new(new DbContextOptionsBuilder<OAuthStore>().UseNpgsql().Options);
    }
}

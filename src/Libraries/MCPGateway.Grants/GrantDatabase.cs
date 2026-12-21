using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MCPGateway.Grants;

internal sealed class GrantDatabase(DbContextOptions<GrantDatabase> options) : DbContext(options)
{
    internal const string Schema = "backend_auth";
    internal DbSet<Grant> Grants => Set<Grant>();
    internal DbSet<Login> Logins => Set<Login>();

    internal DbSet<Continuation> Continuations => Set<Continuation>();

    internal DbSet<Mapping> Mappings => Set<Mapping>();

    internal sealed class Mapping
    {
        public string? FixedName { get; set; }
        public required string Id { get; init; }
        public required Guid Revision { get; init; }
    }

    internal sealed class Registration
    {
        public required string Id { get; init; }
        public required Guid Claim { get; init; }
        public required DateTimeOffset Started { get; init; }
        public string? Payload { get; init; }
    }

    internal sealed class Continuation
    {
        public string? Revision { get; set; }
        public required string Id { get; init; }
        public required byte[] Payload { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    internal sealed class Grant
    {
        public string? Directory { get; set; }
        public string? Revision { get; set; }
        public required string Owner { get; init; }
        public required string Binding { get; set; }
        public required byte[] Payload { get; set; }
        public required byte[] Permissions { get; set; }
        public required DateTimeOffset ExpiresAt { get; set; }
    }

    internal sealed class Login
    {
        public string? Directory { get; init; }
        public string? Reservation { get; init; }
        public string? Assignment { get; init; }
        public string? Previous { get; init; }
        public string? Revision { get; set; }
        public required string Id { get; init; }
        public required string Owner { get; init; }
        public required byte[] Payload { get; set; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasDefaultSchema(Schema);
        builder.Entity<Mapping>().ToTable("named_mappings").HasKey(m => m.Id);
        builder.Entity<Registration>().HasIndex(r => r.Started).HasFilter("\"Payload\" IS NULL");
        builder.Entity<Registration>().ToTable("registrations").HasKey(r => r.Id);
        builder.Entity<Continuation>().HasIndex(r => r.Revision);
        builder.Entity<Continuation>().ToTable("continuations").HasKey(c => c.Id);
        builder.Entity<Continuation>().HasIndex(c => c.ExpiresAt);
        builder.Entity<Grant>().HasIndex(r => r.Directory);
        builder.Entity<Login>().HasIndex(r => r.Directory);
        builder.Entity<Login>().HasIndex(r => r.Assignment);
        builder.Entity<Login>().HasIndex(r => r.Previous);
        builder.Entity<Grant>().HasIndex(r => r.Revision);
        builder.Entity<Grant>().ToTable("named_grants").HasKey(g => g.Owner);
        builder.Entity<Grant>().HasIndex(g => g.ExpiresAt);
        builder.Entity<Login>().HasIndex(r => r.Revision);
        builder.Entity<Login>().ToTable("logins").HasKey(l => l.Id);
        builder.Entity<Login>().HasIndex(l => l.Owner);
        builder.Entity<Login>().HasIndex(l => l.ExpiresAt);
    }

    // Use the authoritative primary's wall clock, including after lock waits. A test clock
    // can advance expiry but cannot grant extra time to a slow replica.
    internal async Task<DateTimeOffset> NowAsync(TimeProvider clock, CancellationToken ct)
    {
        var now = await Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);
        return clock != TimeProvider.System && clock.GetUtcNow() is var simulated && simulated > now ? simulated : now;
    }

    internal static DbContextOptions<GrantDatabase> Options(string? connection) =>
        new DbContextOptionsBuilder<GrantDatabase>().UseNpgsql(connection,
            pg => pg.MigrationsHistoryTable("__EFMigrationsHistory", Schema)).Options;

    internal sealed class Factory : IDesignTimeDbContextFactory<GrantDatabase>
    {
        public GrantDatabase CreateDbContext(string[] args) => new(Options(null));
    }
}

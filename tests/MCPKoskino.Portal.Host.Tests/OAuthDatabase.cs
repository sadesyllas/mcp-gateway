using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

/// <summary>Each test gets its own fresh database in a disposable PostgreSQL server.</summary>
public sealed class OAuthDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:18-alpine").Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    internal async Task<string> CreateAsync(CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(container.GetConnectionString());
        await db.OpenAsync(ct);
        var name = "test" + Guid.NewGuid().ToString("N");
        await using var command = new NpgsqlCommand("CREATE DATABASE " + name, db);
        await command.ExecuteNonQueryAsync(ct);
        return new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name, Timeout = 3, CommandTimeout = 5 }.ConnectionString;
    }

    internal async Task AllowConnectionsAsync(string name, bool enabled, CancellationToken ct)
    {
        await using var control = new NpgsqlConnection(container.GetConnectionString());
        await control.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"ALTER DATABASE {name} WITH ALLOW_CONNECTIONS {enabled}", control);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task<(long Micros, long Memory)> Resources(CancellationToken ct)
    {
        var result = await container.ExecAsync(["cat", "/sys/fs/cgroup/cpu.stat", "/sys/fs/cgroup/memory.current"], ct);
        Assert.Equal(0, result.ExitCode);
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return (long.Parse(lines.Single(s => s.StartsWith("usage_usec ")).Split(' ')[1]), long.Parse(lines.Last()));
    }

    internal async Task BackupAsync(string name, CancellationToken ct)
    {
        var result = await container.ExecAsync(["pg_dump", "-U", "postgres", "-Fc", "-f", "/tmp/" + name, name], ct);
        Assert.Equal(0, result.ExitCode);
    }

    internal async Task<string> RestoreAsync(string name, CancellationToken ct)
    {
        var target = await CreateAsync(ct);
        var database = new NpgsqlConnectionStringBuilder(target).Database!;
        var result = await container.ExecAsync(["pg_restore", "-U", "postgres", "--exit-on-error", "-d", database,
            "/tmp/" + name], ct);
        Assert.Equal(0, result.ExitCode);
        return target;
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();
}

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
        return new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name }.ConnectionString;
    }

    internal async Task AllowConnectionsAsync(string name, bool enabled, CancellationToken ct)
    {
        await using var control = new NpgsqlConnection(container.GetConnectionString());
        await control.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"ALTER DATABASE {name} WITH ALLOW_CONNECTIONS {enabled}", control);
        await command.ExecuteNonQueryAsync(ct);
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();
}

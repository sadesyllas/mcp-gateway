using System.Text.Json;
using System.Text.Json.Serialization;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace MCPKoskino.Redis;

/// <summary>Compose the grant adapter only alongside the proxy's shared Data Protection ring.</summary>
public static class GrantStorage
{
    private sealed class Endpoint
    {
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string User { get; init; }
        public required string Password { get; init; }
    }

    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static ConfigurationOptions Load(string directory)
    {
        try
        {
            var json = File.ReadAllBytes(Path.Combine(directory, "redis_connection"));
            var endpoint = JsonSerializer.Deserialize<Endpoint>(json, Settings);
            if (endpoint == null || Uri.CheckHostName(endpoint.Host) != UriHostNameType.Dns ||
                endpoint.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(endpoint.User) ||
                endpoint.User == "default" || string.IsNullOrWhiteSpace(endpoint.Password))
                throw new JsonException();
            return new ConfigurationOptions
            {
                EndPoints = { { endpoint.Host, endpoint.Port } },
                Ssl = true,
                SslHost = endpoint.Host,
                User = endpoint.User,
                Password = endpoint.Password,
                ConfigurationChannel = "",
                TieBreaker = "",
                AbortOnConnectFail = false,
                BacklogPolicy = BacklogPolicy.FailFast,
                ConnectRetry = 1,
                ConnectTimeout = 2000,
                AsyncTimeout = 2000
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new InvalidDataException("redis_connection: invalid or unavailable");
        }
    }

    /// <summary>Validate the mounted secret at startup and during --validate. Connect only when serving traffic.</summary>
    public static void AddRedisGrants(this IServiceCollection services, PortalConfiguration graph, string directory)
    {
        if (!graph.Portals.Values.Any(p => p.OAuth != null && p.Backends.Any(b => b.Auth is BackendAuthentication.OAuth)))
            return;
        var options = Load(directory);
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(options));
        services.AddSingleton<IGrantStore, RedisGrantStore>();
    }

    /// <summary>Probe the primary without reading credentials. Redis is optional for deployments without interactive storage.</summary>
    public static async Task<bool> ReadyAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            if (services.GetService<IConnectionMultiplexer>() is { } connection)
                await connection.GetDatabase().HashGetAsync("grants:v1:probe", "grant", CommandFlags.DemandMaster).WaitAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException)
        {
            return false;
        }
    }
}

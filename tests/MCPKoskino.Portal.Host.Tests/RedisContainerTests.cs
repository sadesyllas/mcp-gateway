using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed class RedisContainerTests
{
    [Fact]
    public async Task DisposableRedisSupportsRoundTrip()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await using var redis = new RedisBuilder("redis:8.8-alpine").Build();
        await redis.StartAsync(timeout.Token);

        await using var connection = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        var database = connection.GetDatabase();
        Assert.True(await database.StringSetAsync("probe", "ok"));
        Assert.Equal("ok", (string?)await database.StringGetAsync("probe"));
    }
}

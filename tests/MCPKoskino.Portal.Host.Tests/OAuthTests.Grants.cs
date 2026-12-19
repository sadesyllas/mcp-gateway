using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using MCPKoskino.Core;
using MCPKoskino.Redis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed partial class OAuthTests
{
    [Fact]
    public async Task GrantStorageRequiresValidatedTlsSettingsOnlyForInteractiveBackends()
    {
        Assert.Null(one.Services.GetService<IGrantStore>());
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = new JsonArray("issues"));
        Assert.Equal(1, await Program.Main(["--validate", .. graph.Arguments]));
        var file = Path.Combine(graph.Secrets, "redis_connection");
        foreach (var value in new[]
        {
            "seeded-not-json",
            """{"host":"localhost","port":6379,"user":"default","password":"seeded-value"}""",
            """{"host":"localhost","port":6379,"user":"portal","password":"seeded-value","ssl":false}""",
            """{"host":"localhost","port":6379,"user":"portal","password":"seeded-value","port":6379}""",
            """{"host":"localhost","port":6379,"user":"portal","password":""}"""
        })
        {
            File.WriteAllText(file, value);
            var error = Assert.Throws<InvalidDataException>(() => GrantStorage.Load(graph.Secrets));
            Assert.DoesNotContain("seeded-", error.ToString());
        }
        // An unavailable primary fails readiness without affecting liveness.
        File.WriteAllText(file, """{"host":"localhost","port":1,"user":"portal","password":"seeded-value"}""");
        Assert.Equal(0, await Program.Main(["--validate", .. graph.Arguments]));
        await using var portal = await StartAsync(graph, provider);
        using var http = Http(portal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health/ready", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live", Ct)).StatusCode);
        Assert.NotNull(portal.Services.GetService<IGrantStore>());
    }

    [Fact]
    public async Task GrantReplicasShareProtectedKeysAcrossRotationWithRestrictedTlsRedis()
    {
        // A disposable Redis CA is trusted only on this test's multiplexer.
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddDays(1));
        const string config = """
            port 0
            tls-port 6380
            tls-cert-file /tmp/server.pem
            tls-key-file /tmp/server.key
            tls-ca-cert-file /tmp/server.pem
            tls-auth-clients no
            user default off
            user portal on >seeded-acl ~grants:v1:* +ping +echo +hello +info +client|setinfo +client|setname +eval +evalsha +time +hget +hmget +hset +hsetex +hdel +del +pexpireat +pexpiretime
            """;
        await using var redis = new ContainerBuilder("redis:8.8-alpine")
            .WithResourceMapping(Encoding.UTF8.GetBytes(cert.ExportCertificatePem()), FilePath.Of("/tmp/server.pem"))
            .WithResourceMapping(Encoding.UTF8.GetBytes(rsa.ExportRSAPrivateKeyPem()), FilePath.Of("/tmp/server.key"))
            .WithResourceMapping(Encoding.UTF8.GetBytes(config), FilePath.Of("/tmp/redis.conf"))
            .WithCommand("redis-server", "/tmp/redis.conf").WithPortBinding(6380, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6380))
            .Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await redis.StartAsync(timeout.Token);
        graph.Edit("portals/atlassian-mcp", p => p["backends"] = new JsonArray("issues"));
        File.WriteAllText(Path.Combine(graph.Secrets, "redis_connection"), JsonSerializer.Serialize(new
        {
            host = "localhost",
            port = redis.GetMappedPublicPort(6380),
            user = "portal",
            password = "seeded-acl"
        }));
        var options = GrantStorage.Load(graph.Secrets);
        Assert.True(options.Ssl);
        Assert.Equal("localhost", options.SslHost);
        options.TrustIssuer(cert);
        await using var connection = await ConnectionMultiplexer.ConnectAsync(options);
        var caller = new CallerContext(new("public", false, Guid.Parse(Tenant), Guid.NewGuid()), Guid.Parse(Api),
            Guid.Parse(Proxy), Client, DateTimeOffset.UtcNow.AddMinutes(20), ["mcp.access"], [], []);
        IBackendGrant Grant(WebApplication portal) =>
            new RedisGrantStore(connection, portal.Services.GetRequiredService<IDataProtectionProvider>(),
                graph.Load(), TimeProvider.System).Open("atlassian-mcp", "issues", caller);

        var state = await Grant(one).BeginAsync("browser", "seeded-pkce", Ct);
        var pending = await Grant(two).TakeAsync("browser", state, Ct);
        Assert.NotNull(pending);
        Assert.True(await pending.CommitAsync(new BackendTokens("seeded-access", DateTimeOffset.UtcNow.AddHours(1)),
            ["issues.read"], "test", Ct));
        var before = (await Grant(one).ReadAsync(Ct))!;
        var keys = one.Services.GetRequiredService<IKeyManager>();
        var now = DateTimeOffset.UtcNow;
        var rotated = keys.CreateNewKey(now, now.AddDays(90));
        await using var restarted = await StartAsync(graph, provider);
        Assert.Contains(restarted.Services.GetRequiredService<IKeyManager>().GetAllKeys(), k => k.KeyId == rotated.KeyId);
        var after = (await Grant(restarted).ReadAsync(Ct))!;
        Assert.Equal("seeded-access", after.Access(now));
        Assert.Equal(before.Deadline, after.Deadline);
        Assert.True(await Grant(restarted).UpdateAsync(after.Version, new BackendTokens("seeded-next", now.AddMinutes(20)), Ct));
        await using var another = await StartAsync(graph, provider);
        Assert.Equal("seeded-next", (await Grant(another).ReadAsync(Ct))!.Access(now));
        Assert.True(await Grant(another).RemoveAsync(after.Generation, Ct));
        Assert.Null(await Grant(one).ReadAsync(Ct));
    }
}

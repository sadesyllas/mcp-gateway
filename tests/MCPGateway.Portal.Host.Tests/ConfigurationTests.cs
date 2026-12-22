using System.Text.Json;
using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly ExampleGraph graph = new();
    public void Dispose() => graph.Dispose();

    [Fact]
    public void RetentionOnlyChangesOpenIddictHousekeeping()
    {
        Assert.Equal(TimeSpan.FromDays(14), graph.Load().OpenIddictRetention);
        graph.Pruning = "1s";
        var config = graph.Load();
        Assert.Equal(TimeSpan.FromSeconds(1), config.OpenIddictRetention);
        Assert.Equal(TimeSpan.FromDays(1), config.Portals["west.example.org"].Backends.Single().Options.MaxSessionTime);
        foreach (var value in new[] { "0", "00:00:00", "-01:00:00", "15", "01:61:00" })
        {
            graph.Pruning = value;
            graph.Invalid("OpenIddict.MinimumPruningAge");
        }
    }

    [Fact]
    public void SchemaDefaultsMatchEffectiveSettingsAndBackendOverrides()
    {
        var definitions = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema.json")))!["$defs"]!;
        JsonNode Properties(string name) => definitions[name]!["properties"]!;
        Assert.Equal("24h", (string?)Properties("backendSession")["maxDuration"]!["default"]);
        Assert.Null(Properties("backendSession")["storageTtl"]!["default"]);
        Assert.Equal("4MiB", (string?)Properties("limits")["maxTotalResponseSize"]!["default"]);
        Assert.Equal("30s", (string?)Properties("limits")["operationTimeout"]!["default"]);
        Assert.Empty(Properties("tools")["allow"]!["default"]!.AsArray());
        graph.Write("defaults", new JsonObject { ["version"] = 1 });
        graph.Edit("backends/search", f =>
        {
            f.AsObject().Remove("tools");
            f.AsObject().Remove("limits");
        });
        BackendDefinition.Settings Read() => graph.Load().Portals["west.example.org"].Backends.Single().Options;
        var defaults = Read();
        Assert.Equal(TimeSpan.FromDays(1), defaults.MaxSessionTime);
        Assert.Equal(defaults.MaxSessionTime, defaults.StorageTtl);
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.Timeout);
        Assert.Equal(4194304, defaults.MaxBytes);
        Assert.Equal((int)Properties("limits")["maxPages"]!["default"]!, defaults.MaxPages);
        Assert.Equal((int)Properties("limits")["maxTools"]!["default"]!, defaults.MaxTools);
        Assert.Empty(defaults.Allow);
        Assert.Empty(defaults.Deny);
        graph.Edit("defaults", f =>
        {
            f["backendSession"] = new JsonObject { ["maxDuration"] = "4h" };
            f["limits"] = new JsonObject { ["maxPages"] = 5, ["maxTotalResponseSize"] = "5KiB" };
            f["tools"] = new JsonObject { ["allow"] = new JsonArray("*"), ["deny"] = new JsonArray("delete") };
        });
        graph.Edit("backends/search", f =>
        {
            f["backendSession"]!["maxDuration"] = "2h";
            f["limits"]!["operationTimeout"] = "2m";
            f["tools"]!["allow"] = new JsonArray();
            f["tools"]!["deny"] = new JsonArray();
        });
        Assert.Equal(TimeSpan.FromHours(2), Read().StorageTtl);
        Assert.Equal(TimeSpan.FromMinutes(2), Read().Timeout);
        Assert.Equal(5, Read().MaxPages);
        Assert.Equal(5120, Read().MaxBytes);
        Assert.Empty(Read().Allow);
        Assert.Empty(Read().Deny);
        graph.Edit("defaults", f => f["backendSession"]!["storageTtl"] = "20m");
        Assert.Equal(TimeSpan.FromMinutes(20), Read().StorageTtl);
    }

    [Fact]
    public void ContinuationLimitsInheritIndependently()
    {
        graph.Edit("defaults", f => f.AsObject().Remove("continuations"));
        var backend = graph.Load().Portals["east.example.org"].Backends[0];
        Assert.Equal(4, backend.Options.MaxContinuationRounds);
        Assert.Equal(16, backend.Options.MaxRequestedInputs);
        graph.Edit("defaults", f => f["continuations"] = new JsonObject { ["maxRounds"] = 32, ["maxInputs"] = 256 });
        graph.Edit("backends/search", f => f["continuations"]!["maxRounds"] = 1);
        graph.Edit("backends/issues", f => f["continuations"]!["maxInputs"] = 1);
        var pair = graph.Load().Portals["east.example.org"].Backends;
        Assert.Equal(1, pair[0].Options.MaxContinuationRounds);
        Assert.Equal(256, pair[0].Options.MaxRequestedInputs);
        Assert.Equal(32, pair[1].Options.MaxContinuationRounds);
        Assert.Equal(1, pair[1].Options.MaxRequestedInputs);
    }

    [Theory]
    [InlineData("maxRounds", 33)]
    [InlineData("maxInputs", 257)]
    [InlineData("maxRounds", 0)]
    [InlineData("maxInputs", -1)]
    public void RejectsUnboundedContinuations(string key, int value)
    {
        graph.Edit("backends/search", f => f["continuations"]![key] = value);
        graph.Invalid(key);
        graph.Edit("defaults", f => f["continuations"]![key] = value);
        graph.Invalid("defaults");
    }

    [Fact]
    public void ExamplesShareDefinitionsButKeepPortalIdentityAndOrder()
    {
        var snapshot = graph.Load();
        Assert.Empty(snapshot.Warnings);
        Assert.Empty(snapshot.TrustedProxies);
        var east = snapshot.Portals["EAST.example.org"];
        var west = snapshot.Portals["west.example.org"];
        Assert.Same(east, snapshot.Portals["alias.example.org"]);
        Assert.NotEqual(east.Id, west.Id);
        Assert.Equal("https://east.example.org/mcp", east.Resource.AbsoluteUri);
        Assert.Equal(east.Policy.AnyOf.ToArray(), west.Policy.AnyOf.ToArray());
        Assert.False(east.Policy.AnyOf[0].IsApplication);
        Assert.True(east.Policy.AnyOf[1].IsApplication);
        Assert.Equal(2, east.Policy.AnyOf[1].Tenants.Length);
        Assert.Equal(["search", "issues"], east.Backends.Select(b => b.Id));
        var search = Assert.Single(west.Backends);
        Assert.Same(search, east.Backends[0]);
        Assert.Equal(TimeSpan.FromDays(1), search.Options.MaxSessionTime);
        Assert.Equal(TimeSpan.FromDays(1), search.Options.StorageTtl);
        Assert.Equal(TimeSpan.FromSeconds(5), search.Options.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(20), east.Backends[1].Options.Timeout);
        Assert.Equal(TimeSpan.FromHours(8), east.Backends[1].Options.StorageTtl);
        var credentials = Assert.IsType<BackendAuthentication.Headers>(search.Auth);
        Assert.Equal("Bearer seeded-credential", credentials.Fixed[0].Value.Reveal());
        Assert.DoesNotContain("seeded-", credentials.Fixed[0].ToString());
    }

    [Fact]
    public void ObjectMappingsResolveToOneBackendAndFiltersCannotWidenIt()
    {
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"name":"search"}]"""));
        var graph1 = graph.Load();
        Assert.Same(graph1.Portals["west.example.org"].Backends.Single(), graph1.Portals["east.example.org"].Backends[0]);
        graph.Edit("portals/east", p => p["backends"] = JsonNode.Parse("""
            [{"name":"search","tools":{"allow":["read","search","new","delete","Search"],"deny":["read"]}},{"name":"issues"}]
            """));
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"name":"search","tools":{"allow":[]}}]"""));
        foreach (var all in new[] { false, true })
        {
            graph.Edit("backends/search", b => b["tools"]!["allow"] = all ? new JsonArray("*") : new JsonArray("search", "read"));
            var snapshot = graph.Load();
            var east = snapshot.Portals["east.example.org"].Backends;
            var west = snapshot.Portals["west.example.org"].Backends.Single();
            Assert.Equal(["find", "issue"], east.Select(b => b.Code));
            Assert.Equal("find", west.Code);
            Assert.Same(west.Auth, east[0].Auth);
            Assert.Equal(west.Endpoint, east[0].Endpoint);
            Assert.False(east[0].Options.AllowAll);
            Assert.Equal(all ? ["Search", "new", "search"] : new[] { "search" }, east[0].PolicyNames());
            Assert.False(west.Options.AllowAll);
            Assert.Empty(west.PolicyNames());
        }
    }

    [Fact]
    public void ListOverridesReplaceDefaultsAndExplicitEmptyClearsThem()
    {
        graph.Edit("defaults", f =>
        {
            f["tools"]!["allow"] = new JsonArray("not_in_backend");
            f["backendSession"] = new JsonObject { ["storageTtl"] = "15m" };
        });
        graph.Edit("backends/search", f => f["tools"]!["deny"] = new JsonArray());
        var backends = graph.Load().Portals["east.example.org"].Backends;
        Assert.Equal(["search", "read"], backends[0].Options.Allow);
        Assert.Empty(backends[0].Options.Deny);
        Assert.Equal(["delete"], backends[1].Options.Deny);
        Assert.Equal(TimeSpan.FromMinutes(15), backends[1].Options.StorageTtl);
    }

    [Theory]
    [InlineData("{\"version\":1,\"seeded-field\":}", "line 1")]
    [InlineData("{\"version\":1,\"version\":1}", "version")]
    [InlineData("{\"version\":2}", "version")]
    [InlineData("{\"version\":1,\"seeded-key\":true}", "unknown")]
    [InlineData("{\"version\":1,\"limits\":null}", "limits")]
    [InlineData("{\"version\":1,\"limits\":{\"operationTimeout\":\"\\uD800\"}}", "operationTimeout")]
    [InlineData("{\"version\":1,\"limits\":{\"operationTimeout\":\"00:00:00\"}}", "operationTimeout")]
    [InlineData("{\"version\":1,\"limits\":{\"maxPages\":-1}}", "maxPages")]
    [InlineData("{\"version\":1,\"trustedProxies\":[\"*\"]}", "unknown")]
    public void RejectsMalformedOrAmbiguousInput(string json, string location)
    {
        File.WriteAllText(Path.Combine(graph.Root, "defaults.json"), json);
        graph.Invalid(location);
    }

    [Theory]
    [InlineData("backends/issues", "id", "\"search\"")]
    [InlineData("backends/issues", "code", "\"FIND\"")]
    [InlineData("backends/issues", "code", "\"a__b\"")]
    [InlineData("portals/east", "policy", "\"seeded-missing\"")]
    [InlineData("portals/east", "hosts", "[\"east.example.org\",\"WEST.example.org\"]")]
    [InlineData("portals/east", "hosts", "[\"*.example.org\"]")]
    [InlineData("portals/east", "backends", "[\"search\",\"search\"]")]
    [InlineData("portals/east", "backends", "[\"unknown\"]")]
    [InlineData("portals/east", "apiAudiences", "[]")]
    [InlineData("portals/east", "origin", "\"https://east.example.org/path\"")]
    [InlineData("policies/internal", "anyOf", "[]")]
    public void RejectsInvalidGraph(string file, string field, string json)
    {
        graph.Edit(file, f => f[field] = JsonNode.Parse(json));
        graph.Invalid(field is "id" or "policy" or "apiAudiences" or "anyOf" ? "unknown" : field);
    }

    [Theory]
    [InlineData("kind", "\"application\"")]
    [InlineData("requiredScopes", "[]")]
    [InlineData("anyRole", "[]")]
    [InlineData("tenants", "[]")]
    [InlineData("clientIds", "[\"invalid\"]")]
    [InlineData("audiences", "[\"55555555-5555-4555-8555-555555555555\"]")]
    public void PolicyCannotWidenAccess(string field, string json)
    {
        graph.Edit("policies/internal", f => f[field] = JsonNode.Parse(json));
        graph.Invalid("policies");
    }

    [Theory]
    [InlineData("2")]
    [InlineData("02:00")]
    [InlineData("00:00:02.")]
    [InlineData("1:00:00")]
    [InlineData("00:00:00.12345678")]
    [InlineData("00:00:00.0000000")]
    [InlineData("-00:00:01")]
    [InlineData("24:00:00")]
    [InlineData("99999999.00:00:00")]
    public void DurationsRequirePositiveUnitsInDefaultsAndOverrides(string duration)
    {
        graph.Edit("defaults", f => f["backendSession"] = new JsonObject { ["maxDuration"] = duration });
        graph.Invalid("defaults.backendSession.maxDuration");
        graph.Edit("defaults", f => f.AsObject().Remove("backendSession"));
        graph.Edit("backends/issues", f => f["backendSession"]!["maxDuration"] = duration);
        graph.Invalid("backends[0].backendSession.maxDuration");
    }

    [Fact]
    public void DurationsPreserveDaysAndFractionalSeconds()
    {
        graph.Edit("defaults", f => f["backendSession"] = new JsonObject { ["maxDuration"] = "2d" });
        graph.Edit("backends/search", f => f["backendSession"]!["storageTtl"] = "1ms");
        var options = graph.Load().Portals["west.example.org"].Backends[0].Options;
        Assert.Equal(TimeSpan.FromDays(2), options.MaxSessionTime);
        Assert.Equal(TimeSpan.FromMilliseconds(1), options.StorageTtl);
    }

    [Theory]
    [InlineData("010.0.0.1")]
    [InlineData("127.1")]
    [InlineData("2130706433")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("127.0.0.1:443")]
    [InlineData("[::1]:443")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("::ffff:010.0.0.1")]
    public void RejectsAmbiguousOrUnspecifiedProxyAddresses(string literal)
    {
        graph.Proxies = [literal];
        graph.Invalid("TrustedProxies[0]");
    }

    [Theory]
    [InlineData("10.0.0.1", "::ffff:10.0.0.1")]
    [InlineData("::ffff:10.0.0.1", "::ffff:10.0.0.1")]
    [InlineData("::FFFF:0a00:1", "::ffff:10.0.0.1")]
    [InlineData("2001:0DB8:0:0:0:0:0:1", "2001:db8::1")]
    public void NormalizesExactProxyAddresses(string literal, string expected)
    {
        graph.Proxies = [literal];
        Assert.Equal(expected, Assert.Single(graph.Load().TrustedProxies));
    }

    [Theory]
    [InlineData("http://search.example.org")]
    [InlineData("https://seeded-user@search.example.org")]
    [InlineData("https://search.example.org/#secret")]
    [InlineData("https://search.example.org/?token=seeded-value")]
    [InlineData("https://search.example.org/a/../b")]
    [InlineData("https://127.0.0.1/mcp")]
    [InlineData("https://[::1]/mcp")]
    [InlineData("https://10.1.1.1/mcp")]
    [InlineData("https://[fec0::2]/mcp")]
    [InlineData("https://[fd00::2]/mcp")]
    [InlineData("https://169.254.169.254/mcp")]
    public void RejectsIllegalEndpoints(string endpoint)
    {
        graph.Edit("backends/search", f => f["endpoint"] = endpoint);
        graph.Invalid("endpoint");
    }

    [Theory]
    [InlineData("https://10.1.1.1/mcp", "https://169.254.169.254/mcp")]
    [InlineData("https://[fec0::2]/mcp", "https://[fd00:ec2::254]/mcp")]
    [InlineData("https://[fd00::2]/mcp", "https://[fe80::1]/mcp")]
    public void PrivateOptInDoesNotEnableMetadata(string endpoint, string forbidden)
    {
        graph.Edit("backends/search", f =>
        {
            f["endpoint"] = endpoint;
            f["allowPrivate"] = true;
        });
        Assert.True(graph.Load().Portals["east.example.org"].Backends[0].AllowPrivate);
        graph.Edit("backends/search", f => f["endpoint"] = forbidden);
        graph.Invalid("endpoint");
    }

    [Fact]
    public void MissingUnsafeAndTraversingSecretsFailWithoutEcho()
    {
        File.Delete(graph.Token);
        graph.Invalid("secret");
        File.WriteAllText(graph.Token, "seeded-value\r\nInjected: true");
        graph.Invalid("secret");
        graph.Edit("backends/search", f => f["auth"]!["headers"]![0]!["secretFile"] = "../seeded-file");
        graph.Invalid("secret");
    }

    private static JsonNode Relay() => JsonNode.Parse("""
        {
          "mode": "relay",
          "headers": [{"name": "X-Workspace", "value": "seeded-constant"}],
          "mappings": [{"from":"X-External","to":"Authorization","prefix":"Bearer ","required":true}]
        }
        """)!;

    [Fact]
    public void RelayWarnsByRouteAndRejectsCredentialReuse()
    {
        graph.Edit("backends/search", f => f["auth"] = Relay());
        var snapshot = graph.Load();
        Assert.Equal(2, snapshot.Warnings.Length);
        Assert.All(snapshot.Warnings, warning =>
        {
            Assert.Contains("search", warning);
            Assert.Contains("relay", warning);
            Assert.DoesNotContain("seeded-", warning);
        });
        graph.UseIssueHeaders(Relay());
        graph.Invalid("backends");
    }

    [Theory]
    [InlineData("from", "authorization")]
    [InlineData("from", "Cookie")]
    [InlineData("from", "x-forwarded-host")]
    [InlineData("from", "Not A Name")]
    [InlineData("to", "HOST")]
    [InlineData("to", "mcp-session-id")]
    [InlineData("to", "Transfer-Encoding")]
    [InlineData("to", "TraceParent")]
    [InlineData("to", "X-workspace")]
    [InlineData("prefix", "seeded-\r\n")]
    public void RejectsUnsafeHeaderMappings(string key, string value)
    {
        graph.Edit("backends/search", f =>
        {
            f["auth"] = Relay();
            f["auth"]!["mappings"]![0]![key] = value;
        });
        graph.Invalid("auth");
    }

    [Fact]
    public void NeverMergesCredentialsOrAcceptsLiteralAuthorization()
    {
        graph.Edit("backends/search", f => f["auth"]!["mode"] = "oauth");
        graph.Invalid("auth");
        graph.Edit("backends/search", f =>
        {
            f["auth"]!["mode"] = "headers";
            f["auth"]!["headers"]![0] = JsonNode.Parse("""{"name":"Authorization","value":"seeded-value"}""");
        });
        graph.Invalid("value");
    }
}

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
        graph.Edit("defaults", f => f["openIddictRetention"] = "00:00:01");
        var config = graph.Load();
        Assert.Equal(TimeSpan.FromSeconds(1), config.OpenIddictRetention);
        Assert.Equal(TimeSpan.FromDays(1), config.Portals["west.example.org"].Backends.Single().Options.MaxSessionTime);
        foreach (var value in new[] { "0", "00:00:00", "-01:00:00", "15", "01:61:00" })
        {
            graph.Edit("defaults", f => f["openIddictRetention"] = value);
            graph.Invalid("defaults.openIddictRetention");
        }
    }

    [Fact]
    public void SchemaDefaultsMatchEffectiveSettingsAndBackendOverrides()
    {
        var definitions = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema.json")))!["$defs"]!;
        var expected = new JsonObject();
        foreach (var (name, field) in definitions["settings"]!["properties"]!.AsObject())
            if (name != "storageTtl")
                expected[name] = field!["default"]!.DeepClone();
        Assert.Null(definitions["settings"]!["properties"]!["storageTtl"]!["default"]);

        void Check()
        {
            var snapshot = graph.Load();
            var backend = snapshot.Portals["west.example.org"].Backends.Single();
            Assert.Equal(definitions["backend"]!["properties"]!["allowPrivate"]!["default"]!.GetValue<bool>(), backend.AllowPrivate);
            Assert.Empty(snapshot.TrustedProxies);
            Assert.Empty(definitions["defaults"]!["properties"]!["trustedProxies"]!["default"]!.AsArray());
            var actual = JsonSerializer.SerializeToNode(backend.Options, JsonSerializerOptions.Web);
            Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected}, got {actual}");
        }

        graph.Edit("defaults", f =>
        {
            f.AsObject().Remove("settings");
            f.AsObject().Remove("trustedProxies");
        });
        graph.Edit("backends/search", f => f.AsObject().Remove("settings"));
        expected["storageTtl"] = expected["maxSessionTime"]!.DeepClone();
        Check();

        graph.Edit("defaults", f => f["settings"] = JsonNode.Parse("""
            { "maxSessionTime": "04:00:00", "maxPages": 5, "allowAll": true, "deny": ["delete"] }
            """));
        graph.Edit("backends/search", f => f["settings"] = JsonNode.Parse("""
            { "maxSessionTime": "02:00:00", "allowAll": false, "deny": [] }
            """));
        expected["maxPages"] = 5;
        expected["maxSessionTime"] = "02:00:00";
        expected["storageTtl"] = "02:00:00";
        Check();
        graph.Edit("defaults", f => f["settings"]!["storageTtl"] = "00:20:00");
        expected["storageTtl"] = "00:20:00";
        Check();
    }

    [Fact]
    public void ContinuationLimitsInheritIndependently()
    {
        graph.Edit("defaults", f => f.AsObject().Remove("settings"));
        var backend = graph.Load().Portals["east.example.org"].Backends[0];
        Assert.Equal(4, backend.Options.MaxContinuationRounds);
        Assert.Equal(16, backend.Options.MaxRequestedInputs);
        graph.Edit("defaults", f => f["settings"] = new JsonObject { ["maxContinuationRounds"] = 32, ["maxRequestedInputs"] = 256 });
        graph.Edit("backends/search", f => f["settings"]!["maxContinuationRounds"] = 1);
        graph.Edit("backends/issues", f => f["settings"]!["maxRequestedInputs"] = 1);
        var pair = graph.Load().Portals["east.example.org"].Backends;
        Assert.Equal(1, pair[0].Options.MaxContinuationRounds);
        Assert.Equal(256, pair[0].Options.MaxRequestedInputs);
        Assert.Equal(32, pair[1].Options.MaxContinuationRounds);
        Assert.Equal(1, pair[1].Options.MaxRequestedInputs);
    }

    [Theory]
    [InlineData("maxContinuationRounds", 33)]
    [InlineData("maxRequestedInputs", 257)]
    [InlineData("maxContinuationRounds", 0)]
    [InlineData("maxRequestedInputs", -1)]
    public void RejectsUnboundedContinuations(string key, int value)
    {
        graph.Edit("backends/search", f => f["settings"]![key] = value);
        graph.Invalid(key);
        graph.Edit("defaults", f => f["settings"]![key] = value);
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
        Assert.Same(east.Policy, west.Policy);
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
    public void MappingShorthandAndObjectResolveToOneBackendAndFiltersCannotWidenIt()
    {
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"backend":"search"}]"""));
        var graph1 = graph.Load();
        Assert.Same(graph1.Portals["west.example.org"].Backends.Single(), graph1.Portals["east.example.org"].Backends[0]);
        graph.Edit("portals/east", p => p["backends"] = JsonNode.Parse("""
            [{"backend":"search","prefix":"s","allow":["read","search","new","delete","Search"],"deny":["read"]},"issues"]
            """));
        graph.Edit("portals/west", p => p["backends"] = JsonNode.Parse("""[{"backend":"search","allow":[]}]"""));
        foreach (var all in new[] { false, true })
        {
            graph.Edit("backends/search", b => b["settings"]!["allowAll"] = all);
            var snapshot = graph.Load();
            var east = snapshot.Portals["east.example.org"].Backends;
            var west = snapshot.Portals["west.example.org"].Backends.Single();
            Assert.Equal(["s", "issue"], east.Select(b => b.Code));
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
            f["settings"]!["allow"] = new JsonArray("not_in_backend");
            f["settings"]!["storageTtl"] = "00:15:00";
        });
        graph.Edit("backends/search", f => f["settings"]!["deny"] = new JsonArray());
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
    [InlineData("{\"version\":1,\"settings\":null}", "settings")]
    [InlineData("{\"version\":1,\"settings\":{\"timeout\":\"\\uD800\"}}", "timeout")]
    [InlineData("{\"version\":1,\"settings\":{\"timeout\":\"00:00:00\"}}", "timeout")]
    [InlineData("{\"version\":1,\"settings\":{\"maxPages\":-1}}", "maxPages")]
    [InlineData("{\"version\":1,\"trustedProxies\":[\"*\"]}", "trustedProxies")]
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
        graph.Invalid(field);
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
        graph.Edit("policies/internal", f => f["anyOf"]![0]![field] = JsonNode.Parse(json));
        graph.Invalid(field == "audiences" ? "policy" : "anyOf");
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
    public void DurationsRequireAPositiveFullClockInDefaultsAndOverrides(string duration)
    {
        graph.Edit("defaults", f => f["settings"]!["maxSessionTime"] = duration);
        graph.Invalid("defaults.settings.maxSessionTime");
        graph.Edit("defaults", f => f["settings"]!.AsObject().Remove("maxSessionTime"));
        graph.Edit("backends/issues", f => f["settings"]!["maxSessionTime"] = duration);
        graph.Invalid("backends[0].settings.maxSessionTime");
    }

    [Fact]
    public void DurationsPreserveDaysAndFractionalSeconds()
    {
        graph.Edit("defaults", f => f["settings"]!["maxSessionTime"] = "2.03:04:05.6");
        graph.Edit("backends/search", f => f["settings"]!["storageTtl"] = "00:00:00.0000001");
        var options = graph.Load().Portals["west.example.org"].Backends[0].Options;
        Assert.Equal(new TimeSpan(2, 3, 4, 5, 600), options.MaxSessionTime);
        Assert.Equal(TimeSpan.FromTicks(1), options.StorageTtl);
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
        graph.Edit("defaults", f => f["trustedProxies"] = new JsonArray(literal));
        graph.Invalid("trustedProxies[0]");
    }

    [Theory]
    [InlineData("10.0.0.1", "::ffff:10.0.0.1")]
    [InlineData("::ffff:10.0.0.1", "::ffff:10.0.0.1")]
    [InlineData("::FFFF:0a00:1", "::ffff:10.0.0.1")]
    [InlineData("2001:0DB8:0:0:0:0:0:1", "2001:db8::1")]
    public void NormalizesExactProxyAddresses(string literal, string expected)
    {
        graph.Edit("defaults", f => f["trustedProxies"] = new JsonArray(literal));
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
        graph.Edit("backends/search", f => f["auth"]!["headers"]![0]!["secret"] = "../seeded-file");
        graph.Invalid("secret");
    }

    private static JsonNode Relay() => JsonNode.Parse("""
        {
          "mode": "opaqueHeaderRelay",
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
            Assert.Contains("opaqueHeaderRelay", warning);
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
        graph.Edit("backends/search", f => f["auth"]!["mode"] = "interactiveOAuth");
        graph.Invalid("auth");
        graph.Edit("backends/search", f =>
        {
            f["auth"]!["mode"] = "fixedHeaders";
            f["auth"]!["headers"]![0] = JsonNode.Parse("""{"name":"Authorization","value":"seeded-value"}""");
        });
        graph.Invalid("value");
    }
}

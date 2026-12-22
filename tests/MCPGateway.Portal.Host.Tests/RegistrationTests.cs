using System.Text.Json.Nodes;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed class RegistrationTests
{
    private const string Label63 = "seeded-" + "12345678901234567890123456789012345678901234567890123456";

    [Theory]
    [InlineData("clientSecretFile", "missing")]
    [InlineData("audience", "66666666-6666-4666-8666-666666666666")]
    [InlineData("clientId", "55555555-5555-4555-8555-555555555555")]
    [InlineData("id", "https://169.254.169.254/document")]
    [InlineData("id", "https://example.org/")]
    [InlineData("redirectUris", "http://localhost:1234/return")]
    [InlineData("redirectUris", "http://localhost:37841/callback")]
    [InlineData("redirectUris", "https://other.example.org/return#value")]
    [InlineData("redirectUris", "http://192.168.10.1/return")]
    [InlineData("applicationIdUri", "")]
    [InlineData("applicationIdUri", "api://66666666-6666-4666-8666-666666666666")]
    [InlineData("applicationIdUri", "api://55555555-5555-4555-8555-555555555555/")]
    [InlineData("applicationIdUri", "https://seeded-api-.example.org")]
    [InlineData("applicationIdUri", "https://seeded-api.example.org-")]
    [InlineData("applicationIdUri", "https://" + Label63 + "a.example.org")]
    [InlineData("applicationIdUri", "https://" + Label63 + "." + Label63 + "." + Label63 + "." + Label63)]
    [InlineData("applicationIdUri", "http://api.example.org")]
    [InlineData("applicationIdUri", "https://user@api.example.org")]
    [InlineData("applicationIdUri", "https://api.example.org/")]
    [InlineData("applicationIdUri", "https://api.example.org/a//b")]
    [InlineData("applicationIdUri", "https://api.example.org/a/../b")]
    [InlineData("applicationIdUri", "https://api.example.org/a%2Fb")]
    [InlineData("applicationIdUri", "https://api.example.org/mcp?code=seeded-test")]
    [InlineData("applicationIdUri", "https://api.example.org/mcp#fragment")]
    [InlineData("applicationIdUri", "https://10.1.1.1/api")]
    [InlineData("applicationIdUri", "https://api.example.org/a b")]
    [InlineData("scopes", "insufficient")]
    public void UnsafeOrInconsistentRegistrationFailsBeforeServingTraffic(string key, string value)
    {
        using var graph = new ExampleGraph();
        graph.Edit("portals/east", portal =>
        {
            var oauth = JsonNode.Parse("""
                {
                    "clientId": "44444444-4444-4444-8444-444444444444",
                    "clientSecretFile": "search_token",
                    "audience": "55555555-5555-4555-8555-555555555555",
                    "scopes": ["mcp.access"],
                    "clients": [{
                        "registration": "clientMetadata",
                        "id": "https://client.example.org/oauth.json",
                        "redirectUris": ["https://client.example.org/callback"]
                    }]
                }
                """)!;
            var target = key is "id" or "redirectUris" ? oauth["clients"]![0]! : oauth;
            target[key] = key is "scopes" or "redirectUris" ? new JsonArray(value) : JsonValue.Create(value);
            var client = oauth["clients"]![0]!.DeepClone();
            client["clientId"] = client["id"]!.DeepClone();
            client.AsObject().Remove("id");
            graph.Write("clients/example", client);
            oauth.AsObject().Remove("clients");
            graph.Edit("entra/east", e => e["proxy"] = oauth);
            portal["oauth"] = true;
            portal["clients"] = new JsonObject { ["registered"] = new JsonArray("example") };
        });
        graph.Invalid(key is "id" or "redirectUris" ? "clients" : key == "scopes" ? "portals" : "entra");
    }
}

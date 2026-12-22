using System.Text.Json.Nodes;
using MCPGateway.Configuration;
using Xunit;
using Microsoft.AspNetCore.Builder;

namespace MCPGateway.Portal.Host.Tests;

/// <summary>Each test mutates its own copy of the documented input and disposable secret mount.</summary>
internal sealed class ExampleGraph : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory().FullName;
    internal string Secrets => Path.Combine(Root, "secrets");
    internal string Token => Path.Combine(Secrets, "search_token");
    internal bool OmitProxies { get; set; }
    internal string[] Proxies { get; set; } = [];
    internal string Pruning { get; set; } = "14d";
    internal string[] Arguments => ["--ConfigDirectory", Root, "--SecretDirectory", Secrets,
        "--OpenIddict:MinimumPruningAge", Pruning, .. ProxyArguments];
    private IEnumerable<string> ProxyArguments => OmitProxies ? [] :
        Proxies.Length == 0 ? ["--TrustedProxies=[]"] : Proxies.Select((value, i) => $"--TrustedProxies:{i}={value}");

    internal static JsonArray Mappings(params string[] ids) =>
        new(ids.Select(id => new JsonObject { ["name"] = id }).ToArray());

    internal void Write(string file, JsonNode node)
    {
        var path = Path.Combine(Root, file + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, node.ToJsonString());
    }

    internal void Local()
    {
        foreach (var name in new[] { "entra/local", "clients/cli" })
            Write(name, JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "local", name + ".json")))!);
    }

    internal string? Published { get; set; }
    internal List<(WebApplication App, CancellationToken Stopping)> Hosts { get; } = [];

    internal ExampleGraph()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "examples");
        foreach (var file in Directory.GetFiles(source, "*.json", SearchOption.AllDirectories))
        {
            var target = Path.Combine(Root, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        Directory.CreateDirectory(Secrets);
        File.WriteAllText(Token, "Bearer seeded-credential\n");
    }

    internal PortalConfiguration Load() => ConfigurationLoader.Load(Root, Secrets, OmitProxies ? null : Proxies, Pruning);

    internal void Edit(string file, Action<JsonNode> edit)
    {
        var path = Path.Combine(Root, file + ".json");
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        if (file.StartsWith("backends/", StringComparison.Ordinal))
            foreach (var group in new[] { "limits", "backendSession", "tools", "continuations" })
                node[group] ??= new JsonObject();
        edit(node);
        File.WriteAllText(path, node.ToJsonString());
    }

    // Tests converting the example OAuth backend to headers must also update
    // every assignment that explicitly selects a provider connection.
    internal void UseIssueHeaders(JsonNode? auth = null)
    {
        Edit("portals/internal", p => p["backends"]![0]!.AsObject().Remove("connection"));
        Edit("backends/issues", f => f["auth"] = auth ?? JsonNode.Parse("""
            {"mode":"headers","headers":[{"name":"Authorization","secretFile":"search_token"}]}
            """));
    }

    internal void Invalid(string location)
    {
        var error = Assert.Throws<ConfigurationException>(() => Load());
        Assert.Contains(location, error.Message);
        Assert.DoesNotContain("seeded-", error.ToString());
        Assert.DoesNotContain(Root, error.ToString());
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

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
    internal string[] Arguments => ["--ConfigDirectory", Root, "--SecretDirectory", Secrets];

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

    internal PortalConfiguration Load() => ConfigurationLoader.Load(Root, Secrets);

    internal void Edit(string file, Action<JsonNode> edit)
    {
        var path = Path.Combine(Root, file + ".json");
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        edit(node);
        File.WriteAllText(path, node.ToJsonString());
    }

    // Tests converting the example OAuth backend to headers must also update
    // every assignment that explicitly selects a provider connection.
    internal void UseIssueHeaders(JsonNode? auth = null)
    {
        Edit("portals/internal", p => p["backends"]![0]!.AsObject().Remove("connection"));
        Edit("backends/issues", f => f["auth"] = auth ?? JsonNode.Parse("""
            {"mode":"fixedHeaders","headers":[{"name":"Authorization","secret":"search_token"}]}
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

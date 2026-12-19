using System.Reflection;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Xunit;

namespace MCPKoskino.Portal.Host.Tests;

public sealed class SolutionTests
{
    [Theory]
    [InlineData(typeof(Connections.BackendAccess), "MCPKoskino.Connections")]
    [InlineData(typeof(Backends.BackendClient), "MCPKoskino.Backends")]
    [InlineData(typeof(Gateway.ToolGateway), "MCPKoskino.Gateway")]
    [InlineData(typeof(Product), "MCPKoskino.Core")]
    [InlineData(typeof(Identity.PortalAccess), "MCPKoskino.Identity")]
    [InlineData(typeof(Grants.GrantStorage), "MCPKoskino.Grants")]
    [InlineData(typeof(OAuth.OAuthProxy), "MCPKoskino.OAuth")]
    [InlineData(typeof(PortalConfiguration), "MCPKoskino.Configuration")]
    [InlineData(typeof(Observability.PortalTelemetry), "MCPKoskino.Observability")]
    [InlineData(typeof(Program), "MCPKoskino.Portal.Host")]
    [InlineData(typeof(SolutionTests), "MCPKoskino.Portal.Host.Tests")]
    public void AssembliesAndNamespacesUseTheProductName(Type representative, string project)
    {
        var assembly = representative.Assembly;
        Assert.Equal(project, assembly.GetName().Name);
        Assert.Equal(project, representative.Namespace);
        Assert.Equal("MCPKoskino", assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product);
        Assert.All(assembly.ExportedTypes, type => Assert.StartsWith("MCPKoskino.", type.Namespace));
    }

    [Fact]
    public void CoreIsIndependentOfTheHost()
    {
        Assert.Null(typeof(Product).Assembly.EntryPoint);
        Assert.DoesNotContain(typeof(Product).Assembly.GetReferencedAssemblies(),
            name => name.Name == "MCPKoskino.Portal.Host");
        Assert.Equal(typeof(Program), typeof(Program).Assembly.EntryPoint?.DeclaringType);
    }
}

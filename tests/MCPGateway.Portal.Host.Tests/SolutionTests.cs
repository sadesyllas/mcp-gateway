using System.Reflection;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Xunit;

namespace MCPGateway.Portal.Host.Tests;

public sealed class SolutionTests
{
    [Theory]
    [InlineData(typeof(Connections.BackendAccess), "MCPGateway.Connections")]
    [InlineData(typeof(Backends.BackendClient), "MCPGateway.Backends")]
    [InlineData(typeof(Gateway.ToolGateway), "MCPGateway.Gateway")]
    [InlineData(typeof(Product), "MCPGateway.Core")]
    [InlineData(typeof(Identity.PortalAccess), "MCPGateway.Identity")]
    [InlineData(typeof(Grants.GrantStorage), "MCPGateway.Grants")]
    [InlineData(typeof(OAuth.OAuthProxy), "MCPGateway.OAuth")]
    [InlineData(typeof(PortalConfiguration), "MCPGateway.Configuration")]
    [InlineData(typeof(Observability.PortalTelemetry), "MCPGateway.Observability")]
    [InlineData(typeof(Program), "MCPGateway.Portal.Host")]
    [InlineData(typeof(SolutionTests), "MCPGateway.Portal.Host.Tests")]
    public void AssembliesAndNamespacesUseTheProductName(Type representative, string project)
    {
        var assembly = representative.Assembly;
        Assert.Equal(project, assembly.GetName().Name);
        Assert.Equal(project, representative.Namespace);
        Assert.Equal("MCPGateway", assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product);
        Assert.All(assembly.ExportedTypes, type => Assert.StartsWith("MCPGateway.", type.Namespace));
    }

    [Fact]
    public void CoreIsIndependentOfTheHost()
    {
        Assert.Null(typeof(Product).Assembly.EntryPoint);
        Assert.DoesNotContain(typeof(Product).Assembly.GetReferencedAssemblies(),
            name => name.Name == "MCPGateway.Portal.Host");
        Assert.Equal(typeof(Program), typeof(Program).Assembly.EntryPoint?.DeclaringType);
    }
}

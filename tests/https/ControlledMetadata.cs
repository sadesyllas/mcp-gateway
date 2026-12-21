using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

[assembly: HostingStartup(typeof(MCPGateway.Portal.Host.Tests.ControlledMetadata))]

namespace MCPGateway.Portal.Host.Tests;

/// <summary>Only compiled into the controlled Compose target. No discovery or code exchange reaches Entra.</summary>
public sealed class ControlledMetadata : IHostingStartup
{
    /// <summary>Pin synthetic discovery and a disposable public verification key to the local test portal.</summary>
    public void Configure(IWebHostBuilder builder)
    {
        const string authority = "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111";
        const string issuer = authority + "/v2.0";
        var key = new X509SecurityKey(X509CertificateLoader.LoadCertificateFromFile("/run/secrets/provider.crt"))
        {
            KeyId = "fixture"
        };
        var jwk = new JsonWebKey { Kid = key.KeyId };
        jwk.AdditionalData.Add("issuer", issuer);
        var config = new StaticConfigurationManager<OpenIdConnectConfiguration>(new()
        {
            Issuer = issuer,
            AuthorizationEndpoint = authority + "/oauth2/v2.0/authorize",
            JsonWebKeySet = new JsonWebKeySet { Keys = { jwk } },
            SigningKeys = { key }
        });

        builder.ConfigureServices(services =>
        {
            services.Configure<JwtBearerOptions>("DirectEntra:cloudflare-mcp", options => options.ConfigurationManager = config);
            services.Configure<OpenIdConnectOptions>("EntraSignIn:cloudflare-mcp", options => options.ConfigurationManager = config);
        });
    }
}

using MCPGateway.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using MCPGateway.Observability;
using System.Text.Encodings.Web;
using MCPGateway.Configuration;
using MCPGateway.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenIddict.Validation.AspNetCore;

namespace MCPGateway.OAuth;

internal sealed class ReferenceBearer(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal static string? Select(HttpContext context)
    {
        if (context.Features.Get<PortalDefinition>()?.OAuth is null ||
            context.Request.Headers.Authorization is not [string value] ||
            !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        var token = value.AsSpan(7).TrimStart(' ');
        // The default OpenIddict reference is 256 random bits encoded as unpadded base64url.
        return token.Length == 43 &&
            !token.ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_")
            ? nameof(ReferenceBearer) : null;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        using var authentication = PortalTelemetry.Begin(Operation.ReferenceAuthentication);
        var result = await ValidateAsync();
        authentication?.Complete(result.Succeeded ? Outcome.Success : Outcome.Unauthorized);
        return result;
    }

    private async Task<AuthenticateResult> ValidateAsync()
    {
        if (Request.Query.ContainsKey("access_token"))
            return AuthenticateResult.Fail("Conflicting credentials.");

        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        var portal = Context.Features.GetRequiredFeature<PortalDefinition>();
        if (result.Principal is not { } principal ||
            PortalSession.Read(principal, portal, TimeProvider.GetUtcNow(), Context.RequestServices.GetRequiredService<IMappingRevisions>(), access: true) is not { } caller)
            return AuthenticateResult.Fail("Invalid portal reference.");

        Context.Features.Set(caller);
        Context.Features.Set<IReferenceAuthority>(new ReferenceAuthority(Context.RequestServices.GetRequiredService<OAuthStore>(),
            principal.GetAuthorizationId()!, principal.GetTokenId()!));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        DirectEntra.Challenge(Context, invalid: true);

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) => DirectEntra.Forbidden(Context);
}

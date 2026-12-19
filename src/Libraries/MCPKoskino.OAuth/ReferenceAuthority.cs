using MCPKoskino.Core;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace MCPKoskino.OAuth;

internal sealed class ReferenceAuthority(OAuthStore store, string authorization, string token) : IReferenceAuthority
{
    public string AuthorizationId => authorization;

    public Task<bool> IsCurrentAsync(CancellationToken ct) =>
        store.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT FROM "OpenIddictTokens" t
                JOIN "OpenIddictAuthorizations" a ON a."Id" = t."AuthorizationId"
                WHERE t."Id" = {token} AND a."Id" = {authorization}
                AND t."Status" = {OpenIddictConstants.Statuses.Valid}
                AND a."Status" = {OpenIddictConstants.Statuses.Valid}
                AND t."ExpirationDate" > clock_timestamp()
            ) AS "Value"
            """).SingleAsync(ct);
}

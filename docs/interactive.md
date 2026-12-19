# Enable interactive sign-in

The default local Compose graph only accepts direct Entra credentials.
To enable the OAuth proxy, copy the graph outside the checkout and add an
`oauth` object to each interactive portal file. The example below belongs
in `portals/east.json`. Replace all sample registrations before use.

```json
{
  "oauth": {
    "clientId": "88888888-8888-4888-8888-888888888888",
    "clientSecret": "east_proxy_secret",
    "audience": "55555555-5555-4555-8555-555555555555",
    "applicationIdUri": "api://55555555-5555-4555-8555-555555555555",
    "scopes": ["mcp.access"],
    "clients": [
      {
        "registration": "preRegistered",
        "id": "desktop",
        "redirectUris": ["http://127.0.0.1/return"]
      },
      {
        "registration": "clientMetadata",
        "id": "https://client.example.org/oauth.json",
        "redirectUris": ["https://client.example.org/callback"]
      }
    ]
  }
}
```

## Entra setup

1. Configure the [portal API](configuration.md#direct-entra-access). The
   `audience` GUID must be one of the portal's trusted API audiences. Set
   `oauth.applicationIdUri` to the registered Application ID URI. Use
   `api://` followed by that lowercase GUID, or a canonical HTTPS DNS origin
   with optional path segments of ASCII letters, digits and `-._~`.
   Omit a trailing slash, user information, escapes, empty or dot segments,
   query and fragment. If the API already uses the canonical MCP resource
   (`https://east.example.org/mcp` here), omit the field to retain that default.
   This setting only qualifies delegated scopes for Entra sign-in and
   `/connections`. It never selects an endpoint or adds a JWT audience.
2. Register a separate web application with callback
   `https://east.example.org/signin-entra/east`. The path ends with the portal
   ID. Grant it the listed delegated scopes on that API. The proxy requests
   `openid`, `profile` and the qualified API scopes such as
   `api://55555555-5555-4555-8555-555555555555/mcp.access`. Set `clientId` to this web
   application's GUID and mount its client secret under the named file.
3. Allow the web application in at least one delegated policy alternative.
   A policy's `clientIds` filter checks that Entra application. The MCP client
   is identified separately by the public client ID or metadata URL.
   A single delegated tenant uses its specific v2 authority. Multiple tenants
   use the organizations authority with issuer and policy checks.

## MCP client contract

Use the canonical HTTPS origin for browser login. Discover the exact resource
and issuer at `/.well-known/oauth-protected-resource/mcp` or
`/.well-known/oauth-protected-resource`. Read the issuer metadata at
`/.well-known/oauth-authorization-server`. The issuer includes a trailing
slash. The resource ends in `/mcp`. Send that same HTTPS URL at both
`/authorize` and `/token`, even when Entra uses an `api://` identifier.

Register known public clients only. Check ownership of all callbacks before
adding them. Use exact canonical HTTPS redirects without a fragment or query,
or HTTP on `127.0.0.1` or `[::1]` with a fixed path. Only the numeric
[loopback port](https://www.rfc-editor.org/rfc/rfc8252.html#section-7.3)
may vary. Prefer numeric loopback. For [Claude Code](https://code.claude.com/docs/en/mcp#use-a-fixed-oauth-callback-port)
a pre-registered client can also use an exact `http://localhost:37841/callback`
with its own explicitly configured non-default port. This depends on reliable
local name resolution. See [RFC 8252 §8.3](https://www.rfc-editor.org/rfc/rfc8252.html#section-8.3).
No other port or path matches that registration. The client must repeat
the actual redirect exactly when redeeming its code. Metadata clients need a pinned HTTPS
document URL with a path,
at most 100 characters. Requests to this public URL have a five-second
timeout, a 32 KiB response limit and no redirects. The JSON must include
a matching `client_id`, a nonempty `client_name`, the callback in
`redirect_uris` and `token_endpoint_auth_method` set to `none`.
Grant and response type lists, if supplied, must permit authorization code
flow. The document cannot expand the locally approved callback list.

Start a GET to `/authorize` with `client_id`, `redirect_uri`, `resource`,
`scope=mcp.access`, `response_type=code`, an unpredictable `state` and
the `code_challenge` with `code_challenge_method=S256`. Complete the
sign-in page and choose Finish within ten minutes. The current wizard
connects zero backends. Check the returned state and issuer. Within one
minute, POST form fields `client_id`, `redirect_uri`, `resource`,
`grant_type=authorization_code`, `code` and `code_verifier` to `/token`.
Use the opaque Bearer token at `/mcp`. Restart authorization for renewal.
No portal refresh token is issued. Access ends by the Entra access token's
expiry. Use `/revoke` with form fields `client_id` and `token` to revoke
that reference.

## Shared state and rollout

Mount all secret files read-only under the configured `SecretDirectory` on
every replica. Keep them out of source control. Suppress query strings,
authorization and cookie headers, forms and response bodies in ingress logs.

- `oauth_database` contains an Npgsql connection string pointing at a shared
  PostgreSQL primary. Use a dedicated database and login, authenticated TLS
  with server identity verification, and restricted network access.
- `oauth_signing.pfx` and `oauth_encryption.pfx` are distinct, valid RSA
  certificates with private keys of at least 2048 bits. Use passwordless
  PKCS#12 files in the protected secret mount. The encryption certificate
  also protects the ASP.NET Core Data Protection keys in PostgreSQL.
- Mount the Entra client secret file for each configured proxy registration.
- For interactive OAuth backends, use [PostgreSQL grant storage](grant-storage.md)
  with the same database mount and protected key ring.

Run [configuration validation](configuration.md#validate-a-deployment).
Startup applies the checked-in EF migration and synchronizes client rows before
serving traffic. The database must already exist and the login needs schema
creation and update privileges. Inspect any new EF migration before deployment.
Run a single replica first during a schema change, with other versions drained.

For scheduled rotation, keep the retiring certificates available as
`oauth_signing_previous.pfx` and `oauth_encryption_previous.pfx`.
Drain the old revision and install the new pair consistently on every replica.
OpenIddict prefers the valid certificate with the later expiry. Ensure the new
certificates expire later. Keep previous keys until dependent sessions and
transactions expire, and retain access to certificates needed to decrypt the
Data Protection ring. Rewrap or replace the ring before losing that access.
Replacing the ring invalidates outstanding browser interactions.

Expired interactions are unusable immediately and cleared during subsequent
writes. Schedule removal of expired token records and orphaned authorizations
using the OpenIddict managers after the required audit retention period.
Preserve revocations while a dependent credential could still be presented.
After data loss or a stale restore, follow the [recovery procedure](grant-storage.md#recovery) with traffic closed. Invalidate affected
sessions, tokens and transactions before reopening, or provision an empty
authorization database with new keys and require all clients to sign in again.

## Empty catalog and sign-out

On an interactive portal, open `/connections` in the same browser and sign
in with Entra. Sessions for each client appear newest first with their UTC
sign-in time. You can sign out an active session or cancel one awaiting
code redemption. Expired and revoked entries disappear from the list.
Each sign-out
revokes its authorization and tokens in a single transaction on the shared
primary. A failed operation can be retried. Direct JWTs retain their own
Entra lifecycle. The browser cookie alone never authenticates an MCP call.

For direct delegated access, first discover or list tools. Use the canonical
connections link in the server instructions. A pending request lasts at most
ten minutes or until the direct token expires, whichever comes first.
Sign in as that user, select the verified Entra application ID and confirm it.
Listing again after confirmation starts another request. A manual visit
cannot supply an arbitrary application ID. If pending requests are unavailable,
retry listing after the store recovers. No backends are connected at this
stage. Direct-only deployments need the interactive setup above to enable
this page. Workloads do not use it.

See [client setup and verification](client-verification.md) for the tested
versions, required registrations and live test procedure.

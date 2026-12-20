# Client verification

For the supervised live backend check, follow the [Cloudflare guide](cloudflare.md).
Use the same Entra portal registration, a temporary configuration and the
public Python client. It checks the exact filtered list and makes one read-only
call without printing account data. See the [optional Atlassian trial](atlassian.md)
for its separate redirect requirements and verification history.

The checks below establish front-door compatibility with an empty catalog.

## Using a mapped catalog

Use the public name from this portal's `tools/list` exactly, including the
prefix and `__`. The [same backend](configuration.md#portal-mappings) can
have a different prefix or a smaller set of tools on another portal.
Direct calls face the same restrictions even without listing first.
After a policy change discard old cursors and list again. Restart stale
browser choices and check the new tool access before approving a retained
connection. An unavailable tool or rejected continuation gives no assurance
that a previous request had no effect. Verify the outcome before starting
a new operation.

## Controlled evidence on 2026-12-18

The dated checks below report the server name at the time, before the
[rename](rename.md). These checks used the installed CLIs in disposable profiles and Python in a
temporary virtual environment. HTTPS terminated on an isolated loopback test
proxy with a private test CA. The Kestrel portal, PostgreSQL, client discovery,
PKCE and code redemption were real. The Entra exchanges and the client
metadata document used the controlled provider from the OAuth tests.
A test driver completed the authorization URL from each CLI with that
provider, submitted Finish and returned the callback to the CLI in
`--no-browser` mode. Separate Playwright tests exercise the real browser.
The [live tenant checks](#live-tenant-checks-on-2026-12-19) are separate.

| Client | Registration and verification | Observed MCP version |
| --- | --- | --- |
| Claude Code 2.1.332 | Public pre-registration with fixed localhost callback. Login, authenticated discovery and empty list, independent direct delegated JWT, logout posting to `/revoke`. | 2026-07-28 |
| Codex CLI 0.172.0 | Public pre-registration with numeric loopback. Login and app-server `mcpServerStatus/list` showed OAuth and zero tools. A second entry used a direct delegated JWT. | 2025-06-18 initialize |
| Python `mcp` 2.3.0 on CPython 3.14.6 | `OAuthClientProvider` logged in with both public pre-registration and a pinned Client ID Metadata Document. `ClientSession` discovered MCPKoskino and listed zero tools with both portal references and direct delegated JWTs. | 2026-07-28 discover and 2025-11-25 initialize |

Codex's default metadata client ID requires its own approved document and
redirects. Use an explicit registration for the setup below. With this
Codex version, setting `oauth_resource` in addition to discovery produced
duplicate resource parameters. The portal rejects ambiguous parameters.
Claude Code's random localhost port does not match an exact registration.
No client needs dynamic registration, a shared client secret, URL elicitation
or a tool to complete this flow.

## Live tenant checks on 2026-12-19

### Workload access

The normal image passed validation and readiness on Colima with the private
empty catalog. Disposable client profiles used a loopback-only CONNECT
relay to the SSH tunnel. The relay accepted only the canonical portal
authority on port 443. Clients verified the development certificate and
kept the canonical URL. The portal published no Docker ports.

The dedicated workload acquired a real Entra access token with client
credentials and the API's `.default` scope. The following checks used that
token directly. No delegated or portal tokens were issued during this run.

| Client | Workload result | Observed MCP version |
| --- | --- | --- |
| Claude Code 2.1.332 | `mcp get` reported Connected. | Not exposed by this check |
| Codex CLI 0.172.0 | `mcpServerStatus/list` reported MCPKoskino, bearer authentication, zero tools and no listing error. | Not exposed by this check |
| Python `mcp` 2.3.0 on CPython 3.14.6 | Both sessions reported MCPKoskino, zero tools and no wizard instructions. | 2026-07-28 discover and 2025-11-25 initialize |

The workload received HTTP 400 without a redirect at `/connections`.
The portal logs contained neither the tested bearer nor credential markers.

### Interactive and direct delegated access

The supervised run used the [private deployment](local-https.md#save-credentials-and-run)
with two normal replicas sharing PostgreSQL. The test user completed
sign-in and Finish in the same system browser over the trusted
[loopback relay](local-https.md#enable-ordinary-mac-clients-on-port-443).
The first attempt returned AADSTS50011. After the user corrected the Web
redirect on the proxy registration, all three public pre-registrations
below completed login with S256 and the canonical MCP resource. The proxy
redeemed the Entra codes and each client redeemed a separate portal code.

| Client | Live result |
| --- | --- |
| Codex CLI 0.172.0 on macOS | The app-server reported OAuth, MCPKoskino, zero tools and no listing error. A separate direct entry reported bearer authentication and the same catalog. |
| Claude Code 2.1.332 on macOS | Direct delegated access reported Connected. Interactive login and a fresh authorization after session logout both redeemed codes. The disposable profile triggered missing Keychain prompts and did not retain a usable file credential. Authenticated reference access on macOS remains unverified. |
| Claude Code 2.1.332 on Linux arm64 under Colima | The same client registration and a fresh disposable profile completed login. `mcp get` reported Connected, then Needs authentication after session logout. The test driver opened the CLI's authorization request in the Mac browser and forwarded its matching loopback callback to the waiting client. No container ports were published. |
| Python `mcp` 2.3.0 on CPython 3.14.6 | Both reference and direct delegated sessions reported MCPKoskino, the connections link and zero tools over 2026-07-28 discover and 2025-11-25 initialize. |

The CLI status checks did not expose negotiated protocol versions. See
the controlled evidence above for the versions observed on the wire.

MSAL Python 1.40.0 acquired a delegated token through the separate native
Entra application. After discovery and listing without URL elicitation,
the same user opened `/connections`, selected the verified application and
confirmed it. The pending request was consumed.

A separate test driver sent the Python, Codex and Linux Claude references
to each replica. Each listed zero tools before the corresponding browser
sign-out and received 401 on the next request to each replica afterward.
The direct delegated token continued to work on both. All five session
authorizations and their access tokens ended revoked. The portal logs
passed the credential marker check. The temporary client profiles, test
stack, database and generated portal image were removed.

## Prepare a live run

Use an approved test tenant, disposable browser and client profiles, and a
dedicated database. Keep everything below outside the checkout. The paths
are examples of deployment mounts. Never send tokens, codes or secret values
in chat or put them in command arguments, screenshots or logs.

On Colima, follow the [private environment steps](local-https.md#private-local-environment)
for the local hostname and empty backend list. Use `scripts/local_https.py save-proxy`
for the portal registration and `scripts/local_https.py save-workload` for the
test workload. Have the headless client read the latter directly from
`client-secrets/entra_test_workload_secret` under the environment root.
Only the web proxy uses `secrets/entra_proxy_secret`. The two-replica
example below uses different filenames and a sample backend.

1. Choose a portal DNS name with trusted HTTPS. It can be independent of
   the API Application ID URI.
   Below, replace `east.example.org` throughout. Route the origin to two
   replicas without affinity. Trust only the ingress IP and strip or overwrite
   forwarding headers per the [routing guide](configuration.md).
2. Follow [direct API setup](configuration.md#direct-entra-access) for a v2
   API registration with Application ID URI `api://<API-app-guid>`, delegated scope `mcp.access`, application role `Mcp.Invoke`
   and the `idtyp` claim. Provide a permitted user and a separate authorized
   native Entra application for independent delegated acquisition. Grant a
   test service principal the application role for the headless check.
   Keep the workload credential only in the client's test secret store.
3. Register the [Entra proxy web application](interactive.md#entra-setup)
   with callback `https://east.example.org/signin-entra/east` and grant consent
   for the API scope. Allow the proxy and test native Entra client in the
   delegated policy, and the workload in the application policy. Check the
   user's group and role assignments if those filters are enabled.
4. Copy `config/examples` into a private `/app/config` mount. Keep
   `defaults.json`, `portals/east.json`, `policies/engineering.json` and
   the referenced `backends/search.json` and `backends/issues.json`.
   Exclude unrelated portals and policies. In the retained files replace
   illustrative hostnames, tenant, API and application IDs, roles and groups.
   Update `hosts`, `origin`, `apiAudiences` and the
   [interactive settings](interactive.md). Use these public client entries
   in `oauth.clients` with different IDs for each application.

   ```json
   [
     { "id": "claude", "registration": "preRegistered", "redirectUris": ["http://localhost:37841/callback"] },
     { "id": "codex", "registration": "preRegistered", "redirectUris": ["http://127.0.0.1/callback"] },
     { "id": "python", "registration": "preRegistered", "redirectUris": ["http://127.0.0.1:38081/return"] }
   ]
   ```

5. Mount `/run/secrets/east_proxy_secret` (the `clientSecret` filename),
   `oauth_database`, `oauth_signing.pfx`, `oauth_encryption.pfx` and
   `search_token` as described in [shared state](interactive.md#shared-state-and-rollout).
   Use an inert test value for the sample search backend. This milestone
   performs no backend calls. Configure `ConfigDirectory=/app/config` and
   `SecretDirectory=/run/secrets`. Run the [validation command](configuration.md#validate-a-deployment)
   with those same mounts. Bring up one replica to migrate, then the second
   against the same primary, certificates and configuration. Check readiness.

## Exercise each client

Use a fresh private working directory per CLI. Set `CLAUDE_CONFIG_DIR` and
`CODEX_HOME` to separate empty private directories before running commands.
Use a fresh browser profile. Check the callback URL and select Finish in
the wizard. If the client times out, cancel and repeat login. Abandoned
codes expire within a minute. Transactions expire after ten minutes.

### Claude Code

```sh
claude mcp add --transport http --client-id claude --callback-port 37841 gateway https://east.example.org/mcp
claude mcp login gateway
claude mcp get gateway
```

Expect Connected and an empty tool list. For a separate direct JWT entry,
supply a delegated token through a test-only environment variable and keep
the reference literal when configuring the header.

```sh
claude mcp add --transport http --header 'Authorization: Bearer ${M4_BEARER}' -- direct https://east.example.org/mcp
claude mcp get direct
```

### Codex

Put the following in the isolated `$CODEX_HOME/config.toml`. Populate
`M4_BEARER` in that process only for the second entry.

```toml
mcp_oauth_credentials_store = "file"

[mcp_servers.gateway]
url = "https://east.example.org/mcp"

[mcp_servers.gateway.oauth]
client_id = "codex"
callback_url = "http://127.0.0.1/callback"

[mcp_servers.direct]
url = "https://east.example.org/mcp"
bearer_token_env_var = "M4_BEARER"
```

Run `codex mcp login gateway --scopes mcp.access`. Check the MCP server
list using `/mcp` in Codex or the app-server's `mcpServerStatus/list` after
initialization. Expect authenticated entries and zero tools.

### Independent Python client

Use a disposable virtual environment with `mcp==2.3.0`. Use the SDK's
`OAuthClientProvider` with the server URL, an in-memory token store, and
`OAuthClientInformationFull` with the pre-registered ID `python`, issuer
`https://east.example.org/`, scope `mcp.access`, the registered numeric
redirect, `token_endpoint_auth_method="none"` and `grant_types=["authorization_code"]`.
Have the redirect handler open the browser and the callback handler listen
only on the registered loopback address, returning `AuthorizationCodeResult`
with the original code, state and issuer. Supply the provider as the
`httpx2.AsyncClient` authentication handler for `streamable_http_client`.

Run separate `ClientSession` instances over that transport. Run
`await session.discover()` in one and `await session.initialize()` in the
other. Check `session.server_info.name == "MCPGateway"`, the protocol
version and `(await session.list_tools()).tools == []`. Repeat using direct
Bearer headers without an OAuth handler. Use independently acquired
delegated and client-credentials tokens. The delegated client requests
`api://<API-app-guid>/mcp.access`. The workload requests
`api://<API-app-guid>/.default` through the tenant's client-credentials
grant and should see no wizard instructions.

## Verify the handoff and revoke

- After direct delegated discovery or listing, follow the server instructions
  to `https://east.example.org/connections`. Authenticate with the same user.
  Select and confirm the verified application GUID. Another user must not
  see that request. Expect an empty summary and guidance to list again.
- In the same browser used for each interactive login, visit `/connections`
  and sign out that client. Verify the next request with the old reference
  fails on each replica with 401. The direct JWT remains usable through its
  own expiry if policy still allows it. Repeat login and check that Entra
  authorizes again, with SSO when available. Verify the same behavior on
  expiry. A 503 indicates temporary unavailability. Retry later.
- Record client versions, registration paths, negotiated protocols, server
  identity and outcomes, including failures, without request data. Clear
  temporary credentials with `claude mcp logout gateway` and
  `codex mcp logout gateway`, unset `M4_BEARER` and discard only the
  disposable profiles, mounts and test database.

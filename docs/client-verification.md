# Client verification

For the supervised live backend check, follow the [Cloudflare guide](cloudflare.md).
Use the same Entra portal registration, a temporary configuration and the
public Python client. It checks the exact filtered list and makes one read-only
call without printing account data. See the [optional Atlassian trial](atlassian.md)
for its separate redirect requirements and verification history.

## Operator checklist

1. Rehearse [Docker-only startup](deployment.md#docker-only) on fresh volumes.
   Expect successful validation and readiness on both replicas. The probe
   stops before sign-in. For personal verification, prepare a separate
   [private HTTPS deployment](local-https.md#private-local-environment).
2. Copy the [local graph](../config/examples/local) outside the checkout.
   Replace the synthetic IDs, API audience, proxy registration, secret
   reference and policy using [Entra setup](interactive.md#entra-setup).
   Register exactly `https://auth.mcpgateway.test/signin-entra` as a Web
   redirect on the proxy. Register [client redirects](#prepare-a-live-run)
   separately on the portal. For a different deployment, choose a trusted
   [return origin](interactive.md#shared-entra-return) and configure its DNS,
   TLS and ingress before registration.
3. Assign the [Cloudflare example](cloudflare.md) in a disposable graph.
   Use one mapping for the live check. Validate the graph and mounts with
   [`--validate`](configuration.md#validate-a-deployment). Check that the
   [backend callback](interactive.md#shared-backend-return) for the issuer
   matches the registration. Use public dynamic registration when advertised.
   Run [supervised acceptance](cloudflare.md#supervised-acceptance) before
   opening access. Check `List`, `BackendDiscovery`, `Call` and `BackendCall`
   outcomes in [telemetry](telemetry.md#interpret-the-signals).
4. On another portal, the same backend ID and connection name let the same
   Entra user approve the retained connection without another provider login.
   Each client needs approval on that portal. Use a distinct name for an
   independent account. [Sign-out](interactive.md#connections-and-sign-out)
   ends the selected portal session. Withdrawal removes one client's access
   here. Removing portal access affects all its clients. Only global disconnect
   deletes the shared grant and all its approvals. Direct JWTs keep their own
   lifetime.
5. Before changing deployments, plan [rotation](deployment.md#rotate-credentials)
   and [offline publication](grant-storage.md#publish-a-change). Removing one
   shared mapping leaves the other portal's access intact. Preview and apply
   [final detach](grant-storage.md#disable-the-last-interactive-portal) before
   stopping interactive service permanently. Schedule offline sweeps afterward.

An empty list can follow Skip, withdrawal or the [grant deadline](grant-storage.md#expiry-and-refresh).
The default absolute cap is 24 hours. A shorter storage TTL can end access
earlier. Check eligibility and the connection status before reconnecting.
[Cleanup](grant-storage.md#idle-cleanup) is asynchronous. The default 14-day
minimum age for otherwise eligible OpenIddict records never extends access.
On a shared database outage check readiness, both storage operations and
the accepted generation. If a restore could have undone revocation, keep
traffic closed and [invalidate stale state](grant-storage.md#recovery)
before requiring fresh sign-in and consent.

### Diagnose a missing tool

| Observation | Operator check |
| --- | --- |
| Successful empty list | Verify the prefix, mapping, current policy and approval for this exact client. Look for `Skip`, `Withdraw`, `Disconnect` or expired `Grants`. A workload can use only authorized fixed or mapped credentials. |
| Some backends missing | Look for `BackendDiscovery` failures and admission limits. Check provider availability before asking users to reconnect. |
| Portal 401 | Start a new client login or renew the direct token. A backend refresh cannot extend the portal session. |
| `Refresh` reports `Uncertain` or `InvalidGrant` | Reconnect the affected name. Never resubmit the previous refresh token. |
| `Store` or `Grants` reports `Unavailable` | Check the writable primary, publication lock and protected keys. A surviving direct call does not prove interactive readiness. |
| New tool policy after deployment | Relist from page one. Approve the new scope on each affected portal. Check both cleanup operations for lingering backlog or errors. |

Use the [telemetry checklist](telemetry.md#interpret-the-signals) to correlate
operation outcomes by trace ID. Keep payloads, login links and account
identifiers out of diagnostics.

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

## Investigate a hook error

[HTTP hooks](configuration.md#http-hooks-for-tool-calls) can block each
dispatch independently. When a reply is possible, the MCP error contains
only a code and a message. The service’s safe denial message replaces the
fallback below. A failed stage ends the operation without resumable state.

| Code | Fallback | What happened |
| --- | --- | --- |
| `-32010` | Tool request blocked. | The gateway stopped before sending this round. Earlier rounds may already have run. |
| `-32011` | Tool response withheld. | A response arrived. The gateway withheld the result and any continuation. Effects may already be committed. |

**Do not retry automatically.** Correlate [hook telemetry](telemetry.md#interpret-the-signals)
with the portal, backend and time. Check the trusted service's availability,
decision policy, reply size and remaining operation budget. Confirm effects
through the backend’s independent activity history or a read-only status
check. Escalate an unknown outcome to the backend owner. A successful
list alone cannot verify hooks.

To verify a rollout, use a controlled read-only tool with synthetic inputs.
Check one allowed call and one new call per failure scenario. With both
hooks, expect one before, one dispatch and one after sharing a dispatch ID.
A denied or unavailable before service must produce no dispatch or after
request. A denied or unavailable after service must produce exactly one
dispatch and no result or prompt. Never use a production action to test
whether a previous request completed.

## Compatibility and input support

The portal and each backend negotiate independently. With a 2026-07-28
backend, a complete `input_required` success carrying only `requestState`
continues inside MCPGateway, even for an older caller. Older backends can
serve ordinary calls only. A timeout, dropped response, transport failure
or ambiguous outcome **never** triggers another dispatch.

| Caller | Input available through MCPGateway |
| --- | --- |
| 2025-06-18 or 2025-11-25 initialize | No client-assisted inputs. |
| 2026-07-28 with no elicitation capability, including the independent Cloudflare probe | No client-assisted inputs. |
| 2026-07-28 with `elicitation.form` or empty `elicitation` on each round | Non-sensitive forms with a modern backend and shared PostgreSQL and Data Protection. Controlled tests cover input requests with and without state, acceptance, decline and invalid replies across replicas. |

[Continuation limits](configuration.md#tool-call-continuations) default to
four additional rounds and sixteen inputs per logical call. Each backend can
override them. Waiting for input counts toward the original timeout. The
response byte limit spans all rounds. Do not expect URL prompts, sampling,
filesystem roots or forms on a direct-only deployment. The ordinary client
checks below do not establish interactive form support in the CLIs or SDK.

### Isolated workload matrix

On 2026-12-20 the following Linux arm64 clients used a synthetic direct
Entra application token on a real HTTPS portal. A controlled backend
advertised two tools. The policy allowed only `find__search`. The clients
needed no OAuth registration, sign-in or model turn. These checks cover
the workload path independently of the [live Cloudflare test](cloudflare.md).

| Client | Observed protocol and input capability | Result |
| --- | --- | --- |
| Claude Code 2.1.332 | 2026-07-28 discover and list, elicitation advertised | `mcp get` reported Connected. Observed the list request. The command did not expose its contents or invoke a tool. |
| Codex CLI 0.172.0 | 2025-06-18 initialize, no multi-round forms | App-server status returned only the allowed tool. One explicit `mcpServer/tool/call` succeeded. |
| Python `mcp` 2.3.0 | 2026-07-28 discover without an elicitation handler, then 2025-11-25 initialize | Both sessions listed only the allowed tool and called it successfully once each. |

Run [`tests/clients/check.sh`](../tests/clients/check.sh) from the checkout
root with Bash, Git, tar, npm and a Linux Docker engine. It tests committed
`HEAD`, installs the pinned clients and .NET dependencies in a disposable
setup, then disconnects the container network before launching clients.
Only loopback is used during the test. The temporary server certificate
and test profiles never enter system trust or a real client profile.
Allow space for the SDK image and caches. The script removes its temporary
container and downloaded archives on exit.

The [2026-12-21 Python trial](cloudflare.md#supervised-verification-on-2026-12-21)
verified personal OAuth, the filtered list and one read-only call through
the current shared returns on `auth.mcpgateway.test`. The [earlier CLI
checks](#live-tenant-checks-on-2026-12-20) used the previous local addresses.
The [optional Atlassian trial](atlassian.md) remains unverified separately.

## Controlled browser coverage

See [portal screen checks](portal.md#repeat-the-browser-checks) for the
desktop and mobile capture procedure, failure modes and packaged image
test. These checks use controlled accounts and make no claim about live
provider compatibility.

On 2026-12-20 all ten Playwright cases passed with Linux arm64 Chromium
156.0.8078.159, real Kestrel and PostgreSQL, and controlled providers.
Browser traffic used separate HTTPS origins. The multi-portal fixtures
alternated requests between replicas without affinity. These checks cover
the browser and portal behavior independently of live registration and trust.

| Cases | What passed |
| ---: | --- |
| 2 | [Canonical browser POST and provider return](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.cs) before issuing the client code. |
| 1 | [Concurrent portal logins](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.SharedReturn.cs) through a common Entra return. |
| 4 | [Backend registration reuse](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.SharedBackend.cs) with dynamic and configured registrations, each with and without advertised response issuer support. |
| 1 | [Sequential wizard](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Wizard.cs) separating two clients, users, portals and multiple backends at one endpoint. |
| 1 | [Named connections](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Named.cs) with explicit consent and one cross-portal refresh. |
| 1 | [Stalled connection](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.BrowserIsolation.cs) with independent Keep, Finish and code redemption in four other tabs across two owners and portals. |

The named browser case mapped the same controlled backend twice in each
portal. `default` and `work` used different credentials, prefixes and filters.
West showed no tools after Skip. Approval gave it `west__read` and
`office__read`. The two portals refreshed `default` only once. Removing
one portal's access, replacing the default connection and disconnecting it
left `work` usable. A [loader check](../tests/schema/loader.test.mjs)
rejected two mappings of the same backend and name in one portal, even
with different prefixes.

## Live tenant checks on 2026-12-20

All results in this section used the former portal and callback origins.
Only the [2026-12-21 Python trial](cloudflare.md#supervised-verification-on-2026-12-21)
has verified the new origins. Neither CLI was rerun on them.

The user signed into Entra through the former shared return on a disposable
Colima deployment. The [independent client](cloudflare.md#supervised-verification-on-2026-12-20)
established the personal Cloudflare connection. Both Linux arm64 CLIs used
their public pre-registrations, S256 and separate disposable profiles on
an internal Docker network. A loopback launcher handed each CLI its own
matching browser return in `--no-browser` mode. No model turn ran.

| Client | Live evidence |
| --- | --- |
| CPython 3.14.6 standard library, MCP 2026-07-28 | Skip returned an empty list. Connecting with Minimal returned the exact three allowed tools and one successful read-only call. Keep returned the same list. |
| Codex CLI 0.172.0 | Skip returned OAuth status with zero tools. After approval of the existing connection, app-server verified the exact list and one successful `cf__whoami` call. |
| Claude Code 2.1.332 | After Skip, `mcp get` reported Connected. The portal recorded a successful list without access to the backend. After approval, both backend discovery and listing succeeded. The command showed no catalog contents and did not invoke a tool. |

The CLI status commands did not report the negotiated protocol. See the
[isolated matrix](#isolated-workload-matrix) for the versions observed in
controlled sessions. The first paired logins finished sequentially. A
second unused Claude login timed out while waiting for the browser.
On the next attempt both tabs completed their Entra callbacks before
either client finished. Claude approval and Finish completed first.
Python Keep and Finish then returned the exact filtered list. Each client
received its own return. Neither required a new Cloudflare authorization
or triggered refresh. A later [Keep and list](cloudflare.md#refresh-on-2026-12-20)
triggered exactly one successful refresh. In the [short grant trial](cloudflare.md#short-grant-on-2026-12-20)
the independent client verified loss of access after expiry, successful
reconnection and loss of access immediately after global disconnect.
Both empty lists were successful authenticated responses. These lifecycle
checks used the independent client only.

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
4. For this empty catalog check copy `config/examples/defaults.json`,
   `portals/east.json`, `entra/east.json`, `policies/automation.json` and `policies/engineering.json` into the corresponding
   paths under a private `/app/config` mount. Create an empty `backends/`
   directory and set `"backends": []` in the portal file. Replace
   illustrative hostnames, tenant, API and application IDs, roles and groups.
   Update `hosts` and `origin` on the portal, `apiAudiences` in the Entra
   file and the [interactive settings](interactive.md). Save each value
   below in a separate `clients/<key>.json` file. Set `oauth: true` and
   `clients.registered` to `["claude","codex","python"]` on that portal.

   ```json
   {
     "claude": { "registration": "preRegistered", "redirectUris": ["http://localhost:37841/callback"] },
     "codex": { "registration": "preRegistered", "redirectUris": ["http://127.0.0.1/callback"] },
     "python": { "registration": "preRegistered", "redirectUris": ["http://127.0.0.1:38081/return"] }
   }
   ```

5. Mount `/run/secrets/east_proxy_secret` (the `clientSecretFile` filename),
   `oauth_database`, `oauth_signing.pfx` and `oauth_encryption.pfx`
   as described in [shared state](interactive.md#shared-state-and-rollout).
   Configure `ConfigDirectory=/app/config` and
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
  On a portal without OAuth backend mappings, expect session controls
  with no request or selection. Verify permitted header tools still work.
- Add an OAuth mapping through [offline publication](grant-storage.md#publish-a-change).
  Repeat direct discovery. Under **Applications requesting access**,
  check the full GUID, with the [local name](configuration.md#direct-application-names)
  above it if configured. Another user must not see the request.
  Choose **Review access**. Before approving, verify a new application
  cannot use a saved connection. Skip and relist, then reopen Connections,
  approve one mapping, relist and call a permitted read. Verify the
  other applications and proxy clients have independent approvals.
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

# Enable interactive sign-in

The default local Compose graph only accepts direct Entra credentials.
To enable the broker, copy the graph outside the checkout. Add this
`proxy` to `entra/east.json`. Replace sample IDs before use.

```json
{
  "proxy": {
    "clientId": "44444444-4444-4444-8444-444444444444",
    "clientSecretFile": "east_proxy_secret",
    "applicationIdUri": "api://55555555-5555-4555-8555-555555555555",
    "scopes": ["mcp.access"]
  }
}
```

Add [client files](client-verification.md#operator-checklist) under `clients/`.
In `portals/east.json` set `"oauth": true` and
`"clients": {"registered": ["claude", "codex", "python"]}`.
The sample delegated rule explicitly allows this proxy. Replace the caller
list with `["$proxy"]` to follow the configured proxy on broker-enabled portals.
A rule used on direct-only portals must retain explicit application IDs.

## Entra setup

1. Configure the [portal API](configuration.md#direct-entra-access). The
   `audience` GUID must be one of the portal's trusted API audiences. Set
   `proxy.applicationIdUri` to the registered Application ID URI. Use
   `api://` followed by that lowercase GUID, or a canonical HTTPS DNS origin
   with optional path segments of ASCII letters, digits and `-._~`.
   Omit a trailing slash, user information, escapes, empty or dot segments,
   query and fragment. If the API already uses the canonical MCP resource
   (`https://east.example.org/mcp` here), omit the field to retain that default.
   This setting qualifies delegated scopes for Entra sign-in and
   `/connections`. An `api://` GUID joins the trusted audience set. HTTPS
   identifiers need a separately trusted API GUID. Never use a proxy ID as an API ID.
2. Register a separate web application with the [exact Web redirect](#shared-entra-return).
   For this single portal without `callbackOrigin`, use
   `https://east.example.org/signin-entra/east`. Grant it the listed delegated scopes on that API. The proxy requests
   `openid`, `profile` and the qualified API scopes such as
   `api://55555555-5555-4555-8555-555555555555/mcp.access`. Set `clientId` to this web
   application's GUID and mount its client secret under the named file.
3. Allow the web application in at least one delegated policy alternative.
   A policy's `clientIds` filter checks that Entra application. The MCP client
   is identified separately by the public client ID or metadata URL.
   A single delegated tenant uses its specific v2 authority. Multiple tenants
   use the organizations authority with issuer and policy checks.

## Shared Entra return

Set `callbackOrigin` at the top level of `defaults.json` for two or more
interactive portals. It is optional with one. Use a lowercase canonical
HTTPS DNS origin without a trailing slash, path, wildcard, query, credentials
or fragment. Include a port only if nondefault. Choose a portal's canonical
origin or a separate host, never an alias. For example, with
`"callbackOrigin": "https://auth.example.org"`, register these exact Web
redirects on the respective proxy applications.

| Delegated authorities across interactive portals | Web redirect |
| --- | --- |
| One authority, including several portals using it | `https://auth.example.org/signin-entra` |
| Several authorities, portal using one tenant | `https://auth.example.org/signin-entra/<lowercase-tenant-guid>` |
| Several authorities, portal accepting multiple tenants | `https://auth.example.org/signin-entra/organizations` |

Count distinct authorities after applying each portal's delegated policy.
A portal with multiple delegated tenants always counts as one organizations
authority. Without `callbackOrigin`, a single interactive portal uses its own
origin and `/signin-entra/<portal-id>`. Keep the actual Entra application,
audience, delegated scopes and permitted tenants on each portal. Separate
registrations can use the same return. MCP clients continue to discover,
authorize and redeem only on their own portal.

Provide trusted DNS and TLS on both origins. On a dedicated host, forward
the exact sign-in paths, `/entra/setup`, `/entra/challenge` and the
[backend routes](#shared-backend-return) when enabled. On the
portal allow `/entra/confirm` and `/entra/resume` alongside the ordinary
routes. Preserve the path and overwrite forwarding headers at the trusted
ingress. Exclude query strings, cookies, redirect locations and form data
from logs on both hosts. Keep health probes on internal listeners.
When adding an authority or moving a return, register the resulting paths
before switching the graph, including **all** redirects that change when
crossing between one and several authorities. Validate, drain old replicas,
[publish the change](grant-storage.md#publish-a-change) and retire obsolete redirects. Pending browser actions
must restart after this upgrade or changes to the portal's login settings.
Before [disabling the last interactive portal](grant-storage.md#disable-the-last-interactive-portal),
retire pending returns on the drained primary, even on an empty graph.

For a separate host, first-party browser navigation verifies independent
secure host-only cookies on both origins before the Entra challenge.
Each hop carries a random one-use handle valid for at most one minute.
Entra receives opaque state for the original ten-minute transaction.
Protected PostgreSQL records bind these handles to the portal, authority,
registration, browser and request. The sign-in host redeems the code with
PKCE and verifies identity and nonce. The browser carries only a one-use
receipt back to the original portal. The portal checks the browser binding,
expiry, cancellation and policy before showing the next page.
Keep the same browser throughout.
A missing binding or stale request requires restarting. A database outage
returns a temporary error. No domain-wide sign-in cookie is issued.

### Expired Entra handoff

If your Entra access expires while PostgreSQL saves the authenticated
handoff back to your portal, the sign-in host can still send an HTTP 302
redirect to `/entra/resume`. The protected receipt keeps its original
deadline, which has already passed. Every replica rejects the receipt with
HTTP 400 before opening the wizard.

**Start a fresh sign-in** in your client or reopen `/connections` on your
portal. The gateway has already consumed the callback. Reopening its URL
cannot repeat the Entra exchange.

The late return grants no access. MCPGateway creates no authorization,
code, token, session, backend login, grant or approval. Existing sessions,
grants and permissions remain unchanged. This exception applies only to
the shared Entra return. An expired backend handoff always rolls back
without a redirect.

## Shared backend return

Use the same `callbackOrigin` as Entra. With one interactive portal and no
explicit origin, use its canonical origin. Run [validation](configuration.md#validate-a-deployment)
to print the common URL and, with an explicit issuer, its exact fallback.
For an omitted issuer, offline validation reports that the issuer-specific
path is determined during discovery. Check the resource metadata for the
single same-origin issuer, including its exact path, and confirm the issuer
in its authorization server metadata. Use that issuer in the digest below
or configure it explicitly and rerun validation. Check the metadata before configuring
an allowlist or pre-registered client. Select **only** the applicable URL.

| Issuer metadata | Return path |
| --- | --- |
| `authorization_response_iss_parameter_supported` is true | `/signin-backend` |
| False or omitted | `/signin-backend/<digest>` |

The digest is lowercase SHA-256 hex of the exact UTF-8 issuer, with no added
slash or newline. This gives one distinct path per issuer even when two
issuers use the same host. Backends and portals using the same issuer can
use the same path. Do not configure a wildcard. The portal uses the exact
URL during registration, authorization and token exchange. On success
**and** denial, an advertised `iss` is mandatory. Any supplied `iss` must
match the exact configured issuer once. A missing required value, duplicate,
wrong issuer or wrong path ends the attempt without a fallback.

On the callback host allow the selected paths, `/backend/setup` and
`/backend/challenge`. On each portal allow `/backend/confirm`,
`/backend/resume` and `/connections/complete/<receipt>`. Apply the same
ingress and log protections as for Entra. Keep the provider's registration
separate from the Entra application and the MCP client's own redirect.

Across origins, the browser proves possession of a separate secure host-only
cookie at each host before leaving for the provider. After the provider
redirect, the callback host checks the route and response and hands the
original portal a one-use opaque handle valid for at most a minute. Only
protected server-side storage carries the code. The originating portal
checks the browser and current login again before the PKCE exchange.
Each handoff and the provider state must fit within the login deadline.
When reconnecting, this includes the existing grant's storage deadline.
If a [database wait](grant-storage.md#concurrent-browser-actions) crosses a
deadline, restart sign-in. A consumed handoff cannot be used again.
After an upgrade, restart any pending backend login whose protected state
predates this deadline check.
Use one browser throughout. Incompatible or lost registrations require a
fresh connection. Follow the [cutover](grant-storage.md#registration-cutover)
before replacing an installation with portal-specific redirects.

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
sign-in page and choose Finish within ten minutes. When offered, [connect a backend](#connect-backends) or skip it. Check the returned state and issuer. Within one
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
Upgrade with unchanged bindings. Before changing portals, clients, mappings
or backend trust, [publish the complete graph offline](grant-storage.md#mapping-changes).
A removed client loses its sessions on the affected portal, even if re-added.

For scheduled rotation, keep the retiring certificates available as
`oauth_signing_previous.pfx` and `oauth_encryption_previous.pfx`.
Drain the old revision and install the new pair consistently on every replica.
OpenIddict prefers the valid certificate with the later expiry. Ensure the new
certificates expire later. Keep previous keys until dependent sessions and
transactions expire, and retain access to certificates needed to decrypt the
Data Protection ring. Rewrap or replace the ring before losing that access.
Replacing the ring invalidates outstanding browser interactions.

Expired interactions are unusable immediately. [Idle cleanup](grant-storage.md#idle-cleanup)
reclaims them and prunes eligible tokens, orphaned authorizations and unused
applications. The minimum age defaults to 14 days. Live replay and revocation
dependencies remain protected. Arrange audit retention separately.
After data loss or a stale restore, follow the [recovery procedure](grant-storage.md#recovery) with traffic closed. Invalidate affected
sessions, tokens and transactions before reopening, or provision an empty
authorization database with new keys and require all clients to sign in again.

## Connections and sign-out

On [Your connections](portal.md), **Portal sessions** lists browser
authorizations and **Applications requesting access** lists pending
Entra requests when the portal has at least one OAuth backend mapping.
Use **Backend connections** to manage saved provider access. For example,
**Cloudflare · work** identifies `cloudflare/work`. A separate
`cloudflare/default` can have a different prefix and different approvals.
The card counts approved clients on this portal. Expand **Manage** to
inspect tools, account, access across portals, endpoint,
issuer, requested scopes and, when connected, granted scopes and start time.
An **Unknown** provider account means there is no reliable account label.
Check at the provider before you replace a connection.

On an interactive portal, open `/connections` in the same browser and sign
in with Entra. Sessions for each client appear newest first with their UTC
sign-in time. “Waiting for cli to finish signing in” means that `cli`
has yet to redeem its code. Choose **Cancel sign-in** to stop that login
or **Sign out** to end an active session. Expired and revoked entries
disappear from the list.
Either action revokes the chosen session's authorization and tokens on
the shared primary. It cancels pending connection requests for your identity
on this portal, including other tabs and pending direct clients. Start those
requests again if needed. Other issued sessions, direct Entra JWTs and valid
backend grants retain their own lifetimes. If the selected code is being
redeemed, sign-out either prevents redemption or revokes the resulting
reference too. Check for any separate login that already finished and
sign it out individually. If a busy pending sign-in causes HTTP 503, you
can retry sign-out while its original form is still valid. Reopen
Connections to confirm the final status.
The browser cookie alone never authenticates an MCP call.

The page shows each interactive backend. **Connected** reflects the local
credential deadline. A provider can still refuse a request. An expired
access token with a refresh token can refresh on demand. An expired grant
requires sign-in and appears disconnected after cleanup. **Temporarily
unverifiable** can indicate refresh in progress or unavailable grant storage.
Simply viewing this page does not trigger a refresh.

The wizard and management page show each affected portal's approved clients
and, separately, the clients with pending sign-ins. `entra:` identifies
direct applications and `oauth:` identifies proxy clients, even if their
IDs have identical text. A client can appear in both lists during replacement.

Before removing or replacing access, check who will be affected. A new
approval, renewed approval or additional pending client within the chosen
scope invalidates the confirmation. This includes changes while you sign
in at the provider. The gateway preserves existing access and asks you to
restart. Reopen management or restart login to review the updated list.
An expired or cancelled attempt alone does not require confirmation again.

Open **Manage** on the connection card. Each removal opens a separate
dialog. Check the backend and name, then read the approvals and pending
sign-ins in scope. To go back without submitting anything, choose
**Cancel** in the dialog or press Escape. To confirm, choose the red
button bearing the same action name. Only a pending attempt can be
cancelled if no credential is saved yet.

**Remove portal access** cancels pending sign-ins and removes all client
approvals for this connection on the portal shown. A saved connection
remains available for fresh approval. Other portals keep access. Even
with no local approvals, a sign-in may be in progress here or other
portals may use the connection.

**Disconnect everywhere** cancels pending attempts and removes this
connection's credentials and approvals for your identity across **every
portal**. Other names and backend IDs remain separate even at the same endpoint. The portal
then tries [provider revocation](https://www.rfc-editor.org/rfc/rfc7009)
using the refresh token when available or the access token otherwise.
Local removal stands even if revocation fails or is unsupported. Check
the provider separately for remaining access or to sign out globally.
An in-flight call may finish. List tools again to update your client.

After either action on **Your connections**, check the confirmation
above the refreshed dashboard. It identifies the connection, the clients
in the scope you confirmed and any provider revocation result. The cards
below show current access. An attempt can expire or a client can lose
access between review and submission. A later change can also appear on
the dashboard.

The page uses new one-use forms within the original visit's deadline.
Reloading the submitted form cannot repeat a removal. If the visit ends,
you switch accounts in the same browser during the operation, or the
dashboard cannot be refreshed, a separate result still confirms
the change without showing account details or forms. Reopen Connections
to check access. A removal during a client authorization continues that
wizard instead.

Replicas track the browser’s current management visit with a hash of
its protected account cookie. Signing in with a different account retires
the previous marker. Same-account tabs keep their own deadlines. A marker
alone grants no access and expires with the last eligible visit. Regular
interaction cleanup removes expired markers.

With no backend mappings or only header mappings, the session and sign-out
link remains available. No application request is created and there is no
selection step. With even one OAuth mapping, a direct request can appear
before any tools are visible. Header tools remain independent.

For direct delegated access, first discover or list tools. Use the canonical
connections link in the server instructions. A pending request lasts at most
ten minutes or until the direct token expires, whichever comes first.
Sign in as that user. Check the full GUID, even if a
[local label](configuration.md#direct-application-names) appears above it.
Select a recognized application and choose **Review access**. This consumes
the request and grants nothing. Decide separately for each connection.
Listing again after submission starts another request. From an empty
application list choose **reopen Connections** after listing. It starts a
fresh visit to `/connections`. Reloading a sign-in return or submission
can repeat a consumed request and produce an error. A manual visit
cannot supply an arbitrary application ID. If pending requests are unavailable,
retry listing after the store recovers. Selecting an application starts
the same sequential consent flow. Use this link even for clients that
support form elicitation. The portal never collects credentials in a tool
form. Direct-only deployments need the interactive setup above to enable
this page. Workloads do not use it.

See [client setup and verification](client-verification.md) for the tested
versions, required registrations and live test procedure.

## Connect backends

Assign backends with `auth.mode` set to `oauth` to an interactive
portal. The wizard asks about each one in configuration order. Check the
portal, client ID, backend ID, tool prefix, permitted original names or
exclusions, destination, issuer and scopes. All-tools access includes
new valid tools unless excluded. The provider may expose fewer tools.
A [mapping change](grant-storage.md#mapping-changes) can require you to
approve an existing connection again. On the [review screen](portal.md),
focus or hover over the primary action to trace the proposed connection.
The arrow indicates which client could use that backend. You still need
to submit a decision. A client on another portal has its
own approvals. A matching backend ID and exact name, including the implicit
`default`, select one connection for this Entra user across portals. Different
names allow different provider accounts. They cannot guarantee the accounts
differ. Changing a derived prefix requires reviewing affected access.

- **Allow and connect** opens provider sign-in. Complete it in the same
  browser. The backend account can differ from your Entra identity. Select
  the intended account and site at the provider. The portal does not infer
  identities from unverified token contents. If other sign-ins for the
  same named connection are pending, check the clients and portals above
  the button. A successful first connection cancels those sign-ins across
  all portals. **Skip** leaves them pending.
- **Skip** grants no access. If another client already has a connection,
  you can explicitly let this client use it instead.
- **Allow this client to use the existing connection** gives this portal and
  verified client access without another provider login.
- **Keep access** checks your existing approval without changing it. Routine token
  refresh leaves that approval intact. After withdrawal or replacement,
  a stale **Keep access** cannot grant access.
- **Revoke access** removes this client's approval across all its sessions
  on this portal for this connection. This cancels its earlier choices and
  pending sign-ins for this connection, including in other tabs. Other clients
  keep their approvals and pending sign-ins. Start a fresh login to grant
  access again.

Open **Manage connection** to review affected clients and pending
sign-ins before making changes beyond this client. Expanding it does
not submit the form.

- **Allow and replace** reconnects the shared account. Success removes
  every prior approval and cancels pending attempts for this name across
  portals. Only the initiating client here gains access. Declining consent or
  encountering a provider failure leaves existing permissions unchanged.
  Continue with the remaining backends or restart to try again.
- **Remove portal access** and **Disconnect everywhere** have the same
  scope as on the [management page](#connections-and-sign-out). In this
  consent step, read the impact under **Manage connection** first.
  Each opens its own confirmation. **Cancel** in the dialog returns
  to the current step. **Cancel** outside the dialog ends the request.

Changes take effect as you make them. You can finish with none, some or all
of the connections. In the [final review](portal.md#what-moves), check
the client, portal and connections you approved or kept. Choose **Finish**
to return a code to the portal client. Once the client redeems the code,
list tools again. Direct clients can relist
as soon as they complete their choices. Cancelling login issues no portal
code. If the client stops waiting, cancel and restart from the client.
Tabs can advance independently on different connections. Restart after
expiry, a browser account switch or a conflicting change in another tab.
If credentials rotate during disconnect or replacement, review a fresh page
before confirming again. The restart page links to **Connections** so
you can check which grants remain. A rejected provider return ends only
that attempt. If the backend operation expires during a database wait,
the portal rolls back the change. If a return times out, check Connections before
starting a new sign-in. The portal never repeats the provider exchange.
A storage outage can leave a failed attempt listed until it expires.
Check the client and account again before granting access.

Configure explicit OAuth scopes and the trusted HTTPS issuer in the
backend or [auth profile](configuration.md#credentials-and-relay-risk).
Omit the issuer only for unique same-origin discovery. No extra scopes are added. Providers must support path-specific
resource and authorization server metadata, code with S256, public HTTPS
discovery and endpoints on the issuer origin. Configure the exact
[shared backend return](#shared-backend-return) for this issuer.
When the issuer advertises protected resources, the exact configured endpoint
must be one of them. A returned scope outside the requested set fails the
exchange. For refresh, explicitly configure `offline_access` only when needed.
The issuer can advertise it independently of the resource scopes. If the
issuer omits its scope list, the resource must itself advertise this permission.

Backend OAuth access tokens remain opaque. The portal accepts visible ASCII
including colons, JWT and JWE separators and base64 padding. This deliberately
allows more formats than [RFC 6750 section 2.1](https://www.rfc-editor.org/rfc/rfc6750#section-2.1).
At exchange and again before each send, the portal rejects empty and padding-only
tokens, whitespace, controls, non-ASCII, commas, double quotes, backslashes and
fields over 8192 characters including `Bearer `. It sends one unchanged token to
the bound endpoint. Inbound authentication and explicit header mappings retain
their own validation rules.

- `dynamic` requests a public client with token authentication method
  `none`. The response must confirm that method and the exact callback.
  The [registration store](grant-storage.md#lifecycle) reuses the public
  client ID. The portal discards any unsolicited secret in that response.
- `preRegistered` uses `clientId` and an optional `clientSecretFile` or `clientSecretEnv` reference.
  With a secret, the portal prefers HTTP Basic and accepts client secret
  POST when advertised instead.
- `clientMetadata` uses the public HTTPS document URL as `clientId`.
  This requires provider support and a document the provider can reach.

The SDK transport's OAuth callback awaits browser completion inside the client
operation. Its token cache can persist credentials, but that cannot transfer a
waiting callback between replicas. MCPGateway handles authorization separately
and supplies only the approved bearer to each MCP transport send.
See the [Cloudflare guide](cloudflare.md) and [optional Atlassian example](atlassian.md).

## Refresh and recovery

Before each send the portal checks the approved grant on PostgreSQL. If it
has a refresh token, it refreshes on demand in the final tenth of the access
lifetime (at most one minute early) or after the access token expires.
Lists, calls and each protocol continuation share this rule. A refresh
cannot extend the [backend session cap](grant-storage.md#lifecycle), reset
a call's timeout or repeat a dispatched tool. The current tool must still
be allowed and discovered for the same grant generation.

The portal repeats trusted metadata discovery and uses the existing client
registration, resource and original permissions. It never requests more
scopes on refresh. An advertised revocation endpoint must pass the same
issuer and URL checks as the token endpoint. Malformed metadata stops
connection and refresh before submission. Existing grants and approvals
remain available for a later request within their original lifetimes.
A valid change to a bound endpoint requires reconnection.
The same [opaque bearer checks](#connect-backends)
apply to renewed access. A valid response can rotate the refresh token or
omit it to retain the current one under [RFC 6749 §6](https://www.rfc-editor.org/rfc/rfc6749#section-6).
An invalid response or a lost reply can leave rotation uncertain. In that case
the portal requires a new connection. It also requires one on `invalid_grant`,
expiry without refresh or the end of storage or session lifetime.

A live owner preserves the grant after a clear transient rejection or a
DNS, connection or TLS failure before it starts writing the refresh form.
This includes a timeout while connecting. If setup outlasts the grant or
lease, the portal withholds the form. A [conditional lease release](grant-storage.md#lifecycle)
can add up to one second of cleanup after cancellation.
Once the write starts, a lost reply requires reconnection even if the same
network error could also occur during setup. A 403 or 429 from the token
endpoint with new credentials is an uncertain rotation. An explicit
`invalid_grant` requires reconnection even on those statuses.

A backend 403 alone leaves its credential unchanged. An explicit Bearer `invalid_token` on a 401
retires the refused version's access. A later request can refresh when
eligible. The portal never converts a backend refusal to a portal login
challenge. Check the outcome before submitting any new tool call, especially
after a timeout.

If a previously available tool requires reconnection, use the same portal
identity and verified client. For portal OAuth, restart authorization and
choose **Allow and connect** or open **Manage connection** and choose
**Allow and replace**. For direct delegated
access, list tools, open the portal's `/connections` page and select your
client. Verify permissions, finish and list tools again. An explicit tool
allowlist or prior discovery within the call lets the portal provide this
guidance without confirming hidden tools. Other unknown or denied names
receive a generic protocol error.

## Choose a named connection

For a [selectable mapping](configuration.md#selectable-connections),
start authorization from your client. For a direct application, list
tools, open Connections, select the application and choose **Review access**.

1. Check the portal, application, mapping and prefix. **Review** opens
   the consent step for a saved name. **Selected** shows the current
   choice across clients on this mapping. Other clients still need their
   own approval. With no existing approval you can **Skip** this mapping.
2. If offered, type a new name such as `mynewone` and choose **Review new
   connection**. Use a short label, never a secret. The portal checks
   eligibility and capacity. If another tab takes the name or the last
   slot first, start a new review. Unselected connections still take
   slots. Check **Your connections** before disconnecting an unused one.
3. Check the account, destination, scopes and tools. **Allow this client**
   grants access to the saved connection. **Allow this client and sign in**
   opens independent provider login. Choose a different account there if
   needed. A new name does not force the provider to change accounts.
4. **Switch and allow** selects a saved account. **Switch, allow and sign in**
   opens provider login for a new name. Both affect only this mapping.
   Review the clients that lose approval and pending sign-ins that stop.
   On success the previous connection stays saved. You must approve
   the new choice separately for each other client.
   Other mappings, portals and provider accounts stay intact. **Cancel**
   or a declined sign-in leaves previous access unchanged.
5. Finish reviewing the remaining mappings. List tools again. An expired
   or disconnected choice gives no access and never falls back to default.

To replace a saved account on every portal, review its selected name and
open **Manage connection**. Global replacement and **Disconnect everywhere**
affect every approval on that named connection. A mapping switch never
replaces that account. The [storage guide](grant-storage.md#upgrade-for-user-managed-connections)
explains expiry, policy changes and recovery.

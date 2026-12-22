# MCPGateway

**Configuration changed.** The [version 1 file layout](docs/configuration.md#file-layout)
replaces the unreleased format. Only `defaults.json` carries a version.
The host rejects old and mixed files. [Reauthor private graphs](docs/configuration.md#reauthor-an-existing-graph)
separately after completing applicable historical transitions.

**Existing local HTTPS installation?** If using former addresses, complete
the [local address cutover](docs/local-https.md#change-the-local-addresses)
at its pinned transition revision first. Once on the new addresses, use
the compatible revision for the [storage upgrade](docs/local-https.md#upgrade-storage-after-the-address-transition)
with the unchanged graph. Preserve project IDs, volumes, keys and credentials.
Sign in again on changed bindings.

Upgrading from MCPKoskino? Follow the [rename guide](docs/rename.md)
before startup to preserve the existing profile, PostgreSQL volume and sessions.
**Upgrading any interactive deployment from portal-bound grants requires an
[offline migration](docs/grant-storage.md#named-connection-cutover).**
Users must reconnect and grant access again.
For existing named storage, [upgrade with the original complete graph](docs/grant-storage.md#upgrade-for-user-managed-connections).
[Preview and apply changed bindings offline](docs/grant-storage.md#publish-a-change)
before restarting the portal, including [final detach](docs/grant-storage.md#disable-the-last-interactive-portal).
When [switching to derived prefixes](docs/grant-storage.md#switch-to-derived-prefixes),
check the preview for lost selections and approvals even if the public tool names look unchanged.
Interactive replicas [clean both stores while idle](docs/grant-storage.md#idle-cleanup).

**Ingress warning.** If all host sources omit [`TrustedProxies`](docs/configuration.md#ingress),
any peer reaching the listener can select a configured host and claim HTTPS.
Restrict ingress and set exact proxy addresses or `[]` for direct TLS.
The loopback-only HTTP example leaves this unset. The HTTPS override sets `[]`.

MCPGateway selects a portal by HTTPS authority and serves stateless MCP
tool lists and calls at `/mcp`. Authorized clients use direct Entra access
tokens or [interactive reference tokens](docs/interactive.md). Configure
a [backend with fixed or mapped headers](docs/configuration.md#credentials-and-relay-risk)
or [connect OAuth backends](docs/interactive.md#connect-backends)
to expose permitted tools. Review each connection during login and finish
with any subset, including none. Use [connections and sign-out](docs/interactive.md#connections-and-sign-out)
to inspect grants, remove one portal’s access, disconnect a named account
across portals or end one portal session. Review the approved clients and
pending sign-ins listed for each portal. If another client gains access or
starts signing in before removal or replacement finishes, reopen the page to
confirm the updated impact. Each tab has independent one-use forms.
After a removal on **Your connections**, read the confirmation above
the updated dashboard. If the visit has expired or you switched accounts
in another tab, the result appears alone. Reopen Connections to check
current access.
[Keep access and Finish](docs/grant-storage.md#concurrent-browser-actions) can
proceed while a different named connection is waiting. **Revoke access**
affects all of this client's sessions on this portal for the selected
connection. Other clients keep access. [**Keep access**](docs/portal.md#connection-glossary) checks existing
consent and cannot restore withdrawn access. If a backend action expires
during a database wait, the portal rolls back the change and withholds
the redirect. Reopen Connections or restart authorization in the client
after a conflict or expiry.

The [portal screens](docs/portal.md) separate portal sessions
from backend accounts. For example, `cloudflare/default` and
`cloudflare/work` have independent approvals even at one destination.
Check the account and prefix before acting. On **Your connections**,
each card counts approved clients on this portal. Open **Manage** to
inspect tools, provider and access. During consent, open **Manage connection**.
Choose **Remove portal access** to keep the saved connection and end access
here, or **Disconnect everywhere** to delete this named connection across
portals. Review the affected clients and pending sign-ins in the dialog.
Only the red button confirms the change. **Cancel** or Escape returns to
the same step. Use a current browser with [native dialog commands](docs/portal.md#what-moves).
The pages work without JavaScript.
Focus the proposed access control to highlight the link
between the client and connection. At final review, focus **Finish**
to trace the request through the portal to the connections approved
or kept during this login. Removal controls highlight their
scope. These cues use native CSS and SVG and stay static with reduced
motion. Focusing a control never submits a choice.

**HTTP 400 at `/entra/resume`** means you need to start a fresh sign-in.
If your Entra access expires while the sign-in host saves the
[shared Entra handoff](docs/interactive.md#expired-entra-handoff),
the host may still redirect you there with HTTP 302. The protected
handoff keeps its original deadline, so the portal rejects it before
opening the wizard. It grants no access, starts no session or backend
login and leaves existing sessions, grants and permissions unchanged.

The portal [refreshes eligible backend grants](docs/interactive.md#refresh-and-recovery)
on demand. A lost rotation requires reconnecting that backend.
The default stack uses placeholder addresses.
The [Cloudflare check](docs/cloudflare.md) uses independent OAuth and allows
only `whoami`, `search` and `docs`. The [Atlassian v2 example](docs/atlassian.md)
is optional and requires organization approval.
Use the [operator checklist](docs/client-verification.md#operator-checklist) to onboard a portal,
then check [client compatibility](docs/client-verification.md#compatibility-and-input-support)
and [supervised verification](docs/cloudflare.md#supervised-acceptance).
Open the repository folder in VS Code
for [offline JSON completion and diagnostics](docs/configuration.md#edit-configuration-offline).
See [Engineering and Partners](config/examples/shared) for a shared Entra
registration, separate policies, known clients and reusable upstream authentication.
The [configuration guide](docs/configuration.md) covers validation, secrets,
ingress trust and [direct authentication](docs/configuration.md#direct-entra-access).
The local Compose stack starts PostgreSQL alongside the portal. The sample configuration is direct-only.
Interactive portals use PostgreSQL to share OAuth state and [protected backend grants](docs/grant-storage.md).
[Idle cleanup](docs/grant-storage.md#idle-cleanup) runs across both stores.
After an interruption, [database recovery](docs/grant-storage.md#recovery)
checks the publication lock and accepted generation before resuming database work.
See [replica limits and failure handling](docs/capacity.md) for admission,
timeouts, readiness and drain behavior. On a portal with OAuth backends,
eight interactive exchanges can run per replica. Finish and Cancel share
capacity with connection management. A busy portal can return HTTP 429
before consuming a form, callback or code. Observe `Retry-After` and
the original expiry. A refused sign-out or revocation is incomplete.
The portal writes structured audit events and keeps framework request logging
disabled. See [telemetry](docs/telemetry.md) to enable OTLP logs, traces and
metrics and configure safe ingress logging.

For an interactive empty catalog at `https://cloudflare-mcp.mcpgateway.test/mcp`,
use the [local HTTPS setup on Colima](docs/local-https.md). Its proxy Web
redirect is `https://auth.mcpgateway.test/signin-entra`. Follow the
[upgrade steps](docs/local-https.md#change-the-local-addresses)
before reusing a single-name certificate. For multiple interactive portals,
configure a [shared Entra return](docs/interactive.md#shared-entra-return)
in `defaults.json`. The same origin serves [backend OAuth returns](docs/interactive.md#shared-backend-return).
Run `--validate` for the common path and, with an explicit issuer, the exact
fallback. With an implicit issuer, determine the fallback after discovery
using the [verified issuer](docs/interactive.md#shared-backend-return).
Portals share compatible provider registrations. For the same Entra user,
a backend ID and connection name select one retained OAuth grant across
portals. Each portal keeps its own issuer, clients, sessions and approvals. Before upgrading from
portal-specific callbacks, follow the [registration cutover](docs/grant-storage.md#registration-cutover).
Follow the [offline cutover](docs/grant-storage.md#disable-the-last-interactive-portal)
before disabling the last interactive portal.
The [private environment](docs/local-https.md#private-local-environment) guide
covers migration and hidden credential prompts. For [OpenShift deployment](docs/deployment.md#openshift), render the versioned
ConfigMap, Vault references, restricted Deployment and separate TLS Routes.
Read the [offline upgrade and rotation procedure](docs/deployment.md#change-a-deployment)
before switching writers or credentials.

## Review a direct application's request

After a delegated Entra application discovers the portal or lists tools, open
`/connections` as the same user. Under **Applications requesting access**,
check the full application ID against your administrator's records. An
[optional local name](docs/configuration.md#direct-application-names)
can help identify it. Choose **Review access**, then decide separately
for each connection. Opening review grants nothing. Relist tools afterward.

This section appears only on interactive portals with OAuth backends.
Session controls and allowed header tools work without it. A name change
needs a restart. Follow the [deployment checks](docs/deployment.md#verify-access-after-a-change)
before changing mappings or registrations.

## Choose a saved account

Administrators can [enable named choices](docs/configuration.md#selectable-connections)
on individual OAuth mappings after the [storage upgrade](docs/grant-storage.md#upgrade-for-user-managed-connections).
Fixed mappings keep their current behavior. During [client authorization](docs/interactive.md#choose-a-named-connection),
review a saved account or, when allowed, enter a new name and sign in
independently. A switch changes one mapping for your clients on this portal.
Check the listed clients before confirming. Other portals keep their access.
Each client needs separate approval. You can skip an unapproved mapping.

## Choose the tools for each portal

In a portal file, use an ordered list of trusted backend
[mapping objects](docs/configuration.md#portal-mappings). For example, replace the
`backends` property in [east](config/examples/portals/east.json) with this one.

```json
{
  "backends": [
    {"name": "search", "tools": {"allow": ["read"]}},
    {"name": "issues"},
    {"name": "issues", "connection": "work"}
  ]
}
```

East now offers only `find__read` from the sample search backend when
the service returns it. West still uses `find__search` and `find__read`.
The two issues mappings select `default` and `work` independently.
They yield `issue__get_issue` and `work_issue__get_issue`. Enable
interactive sign-in to use them. Different names let users choose separate
accounts, even if they sign in to the same provider twice. Each portal and
verified client needs explicit approval for each connection.
A mapping can only narrow access. Follow the [rollout steps](docs/grant-storage.md#mapping-changes)
before upgrading or changing a live portal. Subsequent tool policy
changes allow fresh approval of a still usable grant without provider login.

## Check tool calls with HTTP hooks

A backend can ask a trusted HTTPS service to approve a request before
dispatch, release a response afterward, or both. Hooks are off by default.
[Review the data shared and example configurations](docs/configuration.md#http-hooks-for-tool-calls)
before enabling them. Each service sees tool arguments and an after hook
also sees successful output. If a tool returns malformed content, the
after service receives only an error indication in place of that output.
Every continuation requires fresh decisions.

A blocked response can hide an action that already took effect. Check
[the error code and backend outcome](docs/client-verification.md#investigate-a-hook-error)
before doing anything that might repeat it.

## Start with Docker Compose

For a **Docker-only interactive setup**, follow the [disposable Compose
quick start](docs/deployment.md#docker-only). It uses the release image,
two local HTTPS names and a dedicated PostgreSQL database. The internal
probe stops before external sign-in. No host ports or trust changes are
needed. [Live HTTPS](docs/deployment.md#live-compose) requires your own
provider registrations, DNS and credentials.

### Direct-only example

For a fresh direct stack, use Python 3 and Docker Compose. From the repository
root, create a disposable PostgreSQL password and example
search credential. Compose mounts the examples and each service's own secrets.
Docker builds the portal with its own .NET SDK.

```sh
export MCPGATEWAY_POSTGRES_PASSWORD="$(docker run --rm postgres:18-alpine cat /proc/sys/kernel/random/uuid)"
export MCPGATEWAY_SEARCH_TOKEN="Bearer $(docker run --rm postgres:18-alpine cat /proc/sys/kernel/random/uuid)"
scripts/compose.py up --build --wait
scripts/compose.py ps
```

Open [liveness](http://127.0.0.1:8080/health/live) and
[readiness](http://127.0.0.1:8080/health/ready) on the loopback interface.
Set `MCPGATEWAY_PORT` before startup to use another local port.
PostgreSQL has no published ports. Use this isolated stack only
for local development. The launcher checks existing Compose projects before
using the default `mcp-gateway`. See [project selection](docs/rename.md#direct-compose-stack)
for existing stacks, overrides and direct Docker commands. Set
`COMPOSE_PROJECT_NAME` explicitly when using multiple Compose files.

To stop the stack and discard its disposable volumes, run
`scripts/compose.py down --volumes --rmi local` and
`unset MCPGATEWAY_POSTGRES_PASSWORD MCPGATEWAY_SEARCH_TOKEN`.

For an automated check, run `tests/compose-smoke.sh`. It builds a separate
stack, checks the portal under an arbitrary unprivileged UID, verifies both
probes, checks shutdown and scans logs for seeded request values. It removes
its own stack and volumes on exit.

## Verify from source

Use stable .NET SDK 11.0.101 or a compatible 11.0.1xx patch.
For an SDK unpacked into the ignored `.dotnet/` directory, set
`export DOTNET_ROOT="$PWD/.dotnet" PATH="$PWD/.dotnet:$PATH"`.

Tests start real Kestrel and use Docker for disposable PostgreSQL instances.
The [two-replica tests](docs/capacity.md#repeat-the-controlled-measurements)
measure PostgreSQL resource use through Linux cgroup v2 inside the container.
They report request rates separately from cleanup passes. Check the
[per-store outcomes](docs/cleanup-sample.tsv) alongside the backlog counts
in the [capacity report](docs/capacity-sample.tsv).
Browser tests run installed Google Chrome headlessly via Playwright. To use
Playwright's installed Chromium instead, set `MCPGATEWAY_BROWSER_CHANNEL=chromium`.
The browser uses an isolated profile and maps the test HTTPS domains to loopback.
With Colima running, configure Testcontainers in the same shell.

```sh
export DOCKER_HOST="$(docker context inspect colima --format '{{.Endpoints.docker.Host}}')"
export TESTCONTAINERS_DOCKER_SOCKET_OVERRIDE=/var/run/docker.sock
```

Run every test from the repository root, including the
[controlled browser journeys](docs/client-verification.md#controlled-browser-coverage).
These use synthetic accounts. Run the [Mac trust simulation and Colima
smoke checks](docs/local-https.md#test-without-changing-mac-trust-or-dns)
separately on macOS. Live verification requires a supervised session.

```sh
python3 tests/https/atlassian_test.py
python3 tests/https/cloudflare_test.py
python3 tests/https/profile_test.py
dotnet --version
dotnet restore MCPGateway.slnx
dotnet build MCPGateway.slnx --configuration Release --no-restore
dotnet test --solution MCPGateway.slnx --configuration Release --no-build
dotnet format MCPGateway.slnx --verify-no-changes --no-restore
dotnet package list --project MCPGateway.slnx --vulnerable --include-transitive --no-restore
dotnet package list --project MCPGateway.slnx --deprecated --include-transitive --no-restore
```

After the Release build, run the [configuration checks](docs/configuration.md#check-the-examples)
on Linux with Node.js 20.19+ and npm, Python 3 and OpenSSL. Only these
tests need Node.js. The first command installs locked test dependencies.
The tests resolve schemas locally and generate disposable credentials.

```sh
npm ci --prefix tests/schema --ignore-scripts
npm test --prefix tests/schema
```

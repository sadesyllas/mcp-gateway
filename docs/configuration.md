# Configure MCPGateway

Start with the [examples](../config/examples) and the [version 1 JSON Schema](../config/schema.json).
Only `defaults.json` has `"version": 1`. The loader also checks references, secret files,
header safety and other rules that a schema cannot enforce. The default graph
uses sample hosts and registrations. The standalone examples reference real
services. No backend requests are made during validation.

## Edit configuration offline

Open the **repository folder** in VS Code with its built-in JSON support.
The [workspace settings](../.vscode/settings.json) select a local schema
by path, including for new files. Save a file in the [layout below](#file-layout)
and request completion inside `{}`. Hover over a field for its meaning.
For example, choose `auth.mode` and `auth.registration` for an OAuth backend
or `kind` in a policy. Completion follows those selections. For a fixed
`Authorization` header, choose `secretFile` and supply the mounted filename.
A missing required field, unknown name or out-of-range limit produces a diagnostic.

| File in the workspace | Local schema |
| --- | --- |
| Graph root `defaults.json` | [Defaults](../config/defaults.schema.json) |
| `backends/*.json`, `cloudflare/cloudflare.json`, `atlassian/atlassian.json` | [Backend](../config/backend.schema.json) |
| Graph root `identities.json` | [Identities](../config/identities.schema.json) |
| `entra/*.json` | [Entra](../config/entra.schema.json) |
| `clients/*.json` | [Client](../config/client.schema.json) |
| `auth/*.json` | [Authentication](../config/auth.schema.json) |
| `policies/*.json` | [Policy](../config/policy.schema.json) |
| `portals/*.json` | [Portal](../config/portal.schema.json) |

For a separate workspace, run these commands from the repository root.
Open the printed folder in VS Code. This copies the default graph. Substitute
`config/examples/local` for `config/examples` for the interactive graph.

```sh
workspace="$(mktemp -d)"
mkdir "$workspace/.vscode" "$workspace/config"
cp .vscode/settings.json "$workspace/.vscode/"
cp config/*.json "$workspace/config/"
cp -R config/examples "$workspace/graph"
printf '%s\n' "$workspace"
```

In an existing workspace, merge the `json.schemas` entries into its settings
and adjust the relative URLs if necessary. Keep all schema files together.
Other editors supporting JSON Schema draft 2020-12 can associate the same
local files. The draft URI identifies the vocabulary. All application
references resolve locally. Never add `$schema` to an application file.
Deploy only the graph and separate secrets. No editor files need mounting.

## Check the examples

From the repository root, follow [Verify from source](../README.md#verify-from-source).
For a configuration-only check on Linux, build the host with
`dotnet build src/Hosts/MCPGateway.Portal.Host --configuration Release`,
then run the two npm commands there. After installation, the tests run
offline. To check just authoring, run `node --test tests/schema/editor.test.mjs`
after `npm ci`. That check also works without .NET.

The full checks use temporary copies and the host's `--validate` command.
They require no live tenant, provider account or running database.

- The default graph uses `config/examples` and a synthetic `search_token`.
- The local graph uses `config/examples/local` with an empty `backends/`
  directory. Its separate secret directory contains a synthetic `proxy_secret`,
  a dummy `oauth_database` connection string and two distinct disposable RSA
  certificates with private keys in `oauth_signing.pfx` and `oauth_encryption.pfx`.
- To try one standalone backend, copy [cloudflare.json](../config/examples/cloudflare/cloudflare.json)
  or [atlassian.json](../config/examples/atlassian/atlassian.json) into the local
  graph's `backends/`. In `portals/cloudflare-mcp.json`, change `backends` to
  `[{"name":"cloudflare"}]` or `[{"name":"atlassian"}]` respectively. The tests validate each
  combination separately with the local synthetic secrets.

Schema checks cover structure, choices and ranges. **Always validate the
assembled graph** before deployment. The startup loader also checks duplicate
properties, exact filenames, references, inherited settings, duration overflow,
integer spellings, authority and header safety, client compatibility and mounted
secrets. A successful check does not establish connectivity or provider consent.

## Validate a deployment

With the [local Compose stack](../README.md#start-with-docker-compose) running,
check the mounted graph from inside the portal container. Keep the same
[project settings and Compose files](rename.md#direct-compose-stack) as startup.

```sh
scripts/compose.py exec -T portal dotnet MCPGateway.Portal.Host.dll --validate
```

With a .NET SDK, prepare a disposable example credential outside the checkout
and run the same check from the repository root.

```sh
secret_dir="$(mktemp -d)"
printf 'Bearer %s\n' "$(uuidgen)" > "$secret_dir/search_token"
dotnet run --project src/Hosts/MCPGateway.Portal.Host -- \
  --validate --ConfigDirectory "$PWD/config/examples" --SecretDirectory "$secret_dir"
```

The command exits with 0 for success or 1 for invalid configuration. File indices
in diagnostics start at zero in ordinal filename order within each directory.
For example, `portals[0].policies[0]` identifies the policy reference in the first
portal file. Startup uses the same loader. A failure keeps liveness available,
returns a bounded error with HTTP 503 at `/health/ready` and blocks portal traffic.

Host settings load once from [appsettings.json](../src/Hosts/MCPGateway.Portal.Host/appsettings.json)
in the working directory, then `appsettings.{Environment}.json`, environment
variables and finally command-line overrides. The same order applies to
maintenance, validation and service. Each source inherits `TrustedProxies` when
absent and replaces the whole list when supplied. Use a JSON array in files,
consecutive keys starting at zero (`TrustedProxies__0=192.0.2.10` in the
environment or `--TrustedProxies:0=192.0.2.10` on the CLI), or the exact
scalar `TrustedProxies='[]'` or `'--TrustedProxies=[]'` to clear it. Never mix
scalar and indexed forms within a source. Nulls, gaps, wildcards, CIDRs
and malformed values invalidate the source even if superseded. Set
`OTEL_EXPORTER_OTLP_ENDPOINT` and the Boolean `OTEL_SDK_DISABLED` here too.
Invalid host bootstrap files can prevent the process from starting.
These layers select one graph. They never merge graph contents.

Resolve each path independently. Explicit `--ConfigDirectory` and
`--SecretDirectory` arguments override the corresponding `ConfigDirectory`
and `SecretDirectory` environment variables. Defaults are `config` relative
to the working directory and `/run/secrets`. These are paths **inside**
the container. The application never searches a home directory. Both
startup and `--validate` use the selected roots for the whole graph,
referenced secrets, database string and OAuth keys. A missing input fails
without searching another root.
Mount the directories read-only. Validate an immutable revision before restarting
the host. JSON and secret changes take effect on restart. For security-sensitive
changes, drain the previous revision before opening traffic to the new one.
For interactive stores [publish changed bindings](grant-storage.md#publish-a-change)
before startup. Save the `Graph` fingerprint from a separately validated,
complete source configuration. A validation run makes no database changes.

## File layout

Build **one complete tree per deployment**. Only `defaults.json` contains
`"version": 1`. Every named definition uses its filename stem as its ID.
Use 1–64 lowercase letters, digits and single internal hyphens. References
use that exact stem without a path, extension or dollar sign. Omit optional
fields instead of using null. Keep unused definitions valid and supply their
secret inputs. The host checks them too.

| File | Purpose |
| --- | --- |
| `defaults.json` | Shared `callbackOrigin` for interactive returns and inherited backend settings. |
| `identities.json` | Optional tenant, application and group GUID aliases. |
| `entra/<id>.json` | API audiences and optional Entra proxy registration. |
| `policies/<id>.json` | One complete delegated or workload rule. |
| `clients/<id>.json` | One known MCP client, including its allowed redirects. |
| `auth/<id>.json` | One outbound authentication profile. |
| `backends/<id>.json` | An HTTPS endpoint, authentication, optional code, limits, filters, connection cap and inline hooks. Private addresses require explicit `allowPrivate`. |
| `portals/<id>.json` | Canonical HTTPS `origin`, optional additional `hosts`, `entra`, nonempty `policies`, ordered `backends` (possibly empty), optional `directApplications`, `oauth` and `clients`. |

For a complete interactive example, open [Engineering](../config/examples/shared/portals/engineering.json)
and [Partners](../config/examples/shared/portals/partners.json). Both use
[corporate](../config/examples/shared/entra/corporate.json) and the same
backend definitions. Each chooses its own rules, MCP clients, connections and
tool filters. Validate with the synthetic setup in [Check the examples](#check-the-examples).
The shared graph requires the proxy environment variable `EXAMPLE_ENTRA_PROXY_SECRET`,
the file `issues_client_secret` and the broker database and key files.
With only Engineering, the callback is `https://auth.example.org/signin-entra`.
Adding Partners changes **both** paths. Register the exact returns printed by
`--validate` before reopening access.

Use literal GUIDs or matching [typed aliases](../config/examples/shared/identities.json).
For example, `$corporate` names a tenant and `$platform-team` names a group.
Each alias has one type. Supported URI positions include the tenant in
`https://login.microsoftonline.com/$corporate/v2.0`, the application in
`api://$mcpgateway-api` and the application segment of API scopes.
The loader does no general string substitution.

A token must satisfy one complete rule from the portal's `policies` list.
Each rule supplies `kind`, `tenants` and any narrower `audiences`, `clientIds`,
`anyRole` and `anyGroup`. Delegated rules require `requiredScopes`.
Workload rules require `anyRole` and cannot request delegated scopes.
On a broker-enabled portal, omitted delegated callers mean just the proxy.
In an explicit list include `$proxy` to allow it. Direct-only portals need
explicit delegated caller IDs. Keep display names in the portal.

The trusted audience set combines `apiAudiences` with the API GUID from an
`api://` proxy Application ID URI. A canonical HTTPS identifier contributes
no GUID. Use `proxy.audience` to choose among several when the URI supplies
no GUID. The proxy client must be distinct from the API. Enable the broker
with `oauth: true`, compatible delegated scopes and
`clients.registered` referencing known client files. Keep `allowRegistration`
absent or false. A configured proxy alone leaves the portal direct-only.

### Inheritance and units

Each backend overrides individual fields of `defaults.json`. Lists replace
whole lists, including empty tool lists. The built-in values are below.

| Group | Fields and defaults |
| --- | --- |
| `backendSession` | `maxDuration` is `24h`. With no `storageTtl` at either level, storage uses the effective duration. A shorter TTL caps storage. |
| `limits` | `operationTimeout` is `30s`, `maxTotalResponseSize` is `4MiB`, `maxPages` is 20 and `maxTools` is 1000. |
| `continuations` | `maxRounds` is 4 and `maxInputs` is 16. |
| `tools` | `allow` and `deny` are both empty. This exposes nothing. |

Use positive whole numbers without leading zeroes, followed by `ms`, `s`,
`m`, `h` or `d` for durations and `B`, `KiB` or `MiB` for bytes. Counts
are JSON integers. The operation timeout fits a timer (at most 4294967294 ms)
and total bytes fit a signed 32-bit integer. The [Issues example](../config/examples/shared/backends/issues.json)
uses an eight-hour cap, a four-hour storage TTL and a two-minute operation budget.

## Database retention

Set `OpenIddict.MinimumPruningAge` in the host settings, or use the
`OpenIddict__MinimumPruningAge` environment variable. The default `14d`
controls eligibility for OpenIddict housekeeping independently of valid
session lifetimes and [backend grant deadlines](grant-storage.md).

## Portal mappings

Write each entry as an object, e.g. `{"name":"cloudflare"}`. Use a fixed
`connection` string only for interactive OAuth backends. Omission selects
`default`. Other names identify independent grants for that backend and owner.
See [selectable connections](#selectable-connections) for user choice.

The backend code defaults to the filename stem. The backend may override it
with 1–64 ASCII letters, digits, hyphens or underscores, starting with a
letter or digit. Neither names nor codes can end with an underscore or contain
`__`. Codes must be unique ignoring case. The default name yields
`code__tool`. Other selections yield `connection_code__tool`, e.g.
`work_cf__docs`. Compare complete prefixes ignoring case for uniqueness.
Fixed mappings reserve their prefixes. Different backends cannot select
overlapping prefixes. Choices on one backend also reserve their selected
and pending prefixes. Dispatch requires the exact spelling. Conflicting
choices and overlong names cannot route a call. A switch invalidates the old route.

A mapping may further restrict `tools.allow` and `tools.deny`. It cannot
set a prefix, endpoint, credentials, scopes or limits. An omitted allowlist
adds no constraint. An empty one hides everything. The original tool name
must match both allowlists and neither denylist. Use `["*"]` to explicitly
allow all at a given level. Keep the narrowest useful permissions.

## Reauthor an existing graph

The previous layout also used version 1. Its repeated IDs, string mappings,
inline policies and old settings are incompatible. There is no automatic
conversion. Keep a protected copy of the complete working graph, key
material and database. Finish any [rename](rename.md), [address](local-https.md#change-the-local-addresses)
and [storage](grant-storage.md#upgrade-for-user-managed-connections) transitions
on their compatible binaries before changing the layout.

1. Work outside the checkout in a fresh directory. Compare every effective
   binding with the original. Preserve portal and backend IDs, exact origins,
   caller lists, audiences, proxy and client IDs, redirect URIs, fixed
   names, selectable IDs, provider endpoints and credentials. Use the
   original policy ID for the first rule file. Give additional rules their
   own names and preserve their order.
2. Move host settings out of defaults. To preserve the previous no-trust
   default, explicitly set `TrustedProxies` to `[]`. Omitting it everywhere
   now trusts every immediate peer. Use identical ingress settings during
   validation, publication and startup. Split registration, policy and
   client files. Keep only the version in the defaults file if no shared
   overrides are needed. Translate previous all-tool access to `["*"]`.
   Inspect every [derived prefix](grant-storage.md#switch-to-derived-prefixes)
   and callback, including prefixes for saved selections. Remove duplicated IDs and
   replace explicit prefixes and string entries with mapping objects.
   Never assume two grants are equivalent just because the filenames match.
3. Validate the complete graph and read-only mounts offline. Compare every
   consumer of shared references, including newly enabled interactions.
   A changed or unrepresentable previous binding requires a planned cutover.
   Drain replicas, preserve protective keys and [publish changes](grant-storage.md#publish-a-change)
   before reopening traffic. Preview effects on approvals, active sessions and
   pending actions. Recheck client-specific listing and calls. Roll back by
   publishing an equivalent earlier **version 1** graph with compatible
   binaries. Retired bindings stay retired.

## Ingress

The two health probes work without a public host or TLS. Other traffic requires a
known authority and HTTPS. A browser's Origin must match the canonical origin.
An absent Origin is allowed. Aliases always produce canonical public URLs.

**Warning.** When every source omits `TrustedProxies` (the shipped host
default), **all immediate peers are trusted**. Anyone reaching the listener
can select a configured host and claim HTTPS. Restrict network access to a
dedicated ingress that strips and replaces client forwarding headers. On
exposed listeners set `[]` for direct HTTPS (as in `compose.https.yaml`) or
list the exact IP addresses of trusted peers. Publish a trust change
[offline](grant-storage.md#publish-a-change) for interactive deployments.

For a trusted peer each supplied field independently replaces the transport
scheme or Host. Empty, repeated and chained values are rejected. Missing
fields and fields from untrusted peers leave the corresponding request
value in effect. Other forwarding headers have no routing authority.

If relying on forwarded headers, for example after TLS termination at an
ingress router, list the immediate proxy's
exact IP in `TrustedProxies` and configure it to overwrite `X-Forwarded-Proto`
and `X-Forwarded-Host` with a single scheme and authority. Alternatively, preserve
the public Host and remove incoming forwarded hosts. Strip all client-supplied
forwarding fields at ingress. Never trust a shared client network. Untrusted peers
cannot set the external scheme or select a portal through forwarding headers.

## Direct Entra access

Follow [Microsoft's MCP API registration guidance](https://learn.microsoft.com/en-us/entra/agent-id/secure-mcp-server-with-entra-id).
Configure **v2 access tokens** on the API. List the API application GUID in
the Entra file’s `apiAudiences`. This GUID is the trusted JWT audience. The Application ID
URI qualifies Entra scopes and can differ from the portal's MCP URL.
For the [local example](../config/examples/local/entra/local.json)
it is `api://<API-app-guid>`. An interactive portal must use the same
identifier for [proxy sign-in](interactive.md#entra-setup). Use separate registrations when
the same access token must never work on two portals.

- A delegated client obtains the exposed API scopes from Entra independently.
  For example, request `api://<API-app-guid>/mcp.access` for the local API's
  `mcp.access` permission. Configure app roles and group object ID
  claims if the chosen rule requires them. Omitted groups or group overage
  cannot satisfy a group filter.
- A workload uses client credentials with `api://<API-app-guid>/.default` for that API.
  Configure [the optional idtyp access token claim](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference)
  on the API and assign the required application role to the service principal.
  The token must identify an app with `idtyp=app` and an object ID. Workloads
  cannot own interactive connections.
- Each request needs one `Authorization: Bearer <access-token>` header.
  Renew the token with Entra. The API checks the signature using public-cloud
  Entra discovery and signing keys at `login.microsoftonline.com` over direct
  HTTPS. The issuer must match a tenant named by this portal's policy.
  A `clientIds` filter checks the calling application's `azp` GUID.
  All scopes and at least one member of each configured role or group set
  must match within a single alternative. Scope and role names are case-sensitive.

A 401 challenge advertises MCPGateway's `mcp.access` scope. The metadata URL in the
challenge is available on portals configured for [interactive sign-in](interactive.md). Direct clients use the configured Entra permissions. A 403 means
the verified caller failed policy. A scope hint is included only when
requesting those scopes could satisfy a delegated alternative.

### Direct application names

To help users check a request, add `directApplications` to a portal file.
See [east](../config/examples/portals/east.json) for the syntax. For each
calling Entra **application (client) ID** in the verified `azp` claim, use
its hyphenated GUID or a typed application alias as the key. Its value has one required field,
`displayName`, a nonblank string without control characters. The loader
rejects zero, malformed and duplicate GUIDs, including case variants.
Use hexadecimal digits in groups of 8, 4, 4, 4 and 12. Uppercase and
lowercase are both valid. Signs and `0x` prefixes are invalid. The
nonblank check treats the byte order mark (U+FEFF) as whitespace.
Run `--validate` against the original JSON. Parsing into a dictionary
before validation can hide duplicate keys.

Names are optional and need not be unique. For a signed-in direct user,
the portal shows the local name above the full GUID or just the GUID when
unmapped. It treats names as plain text and ignores MCP client names.
No Microsoft Graph lookup is involved. Keep these labels free of secrets.
They neither register clients nor change policy, permissions or routing.
In particular, an identical registered MCP client ID still refers to a separate
proxy client. East is direct-only as shipped. To see the labels, enable
[interactive sign-in](interactive.md) and map an OAuth backend.

Restart replicas after a label edit. Compare the updated `Graph` value
with the intended configuration. A label-only change preserves the
accepted authorization bindings and needs no offline publication.

## Credentials and relay risk

Use a backend's inline `auth` object or a plain name referring to an
`auth/<id>.json` profile. A `use` object can replace an OAuth profile's entire
`scopes` list or add distinct fixed `headers` to a headers or relay profile.
Keep issuer, registration, credentials and relay sources in the profile.
A header destination can occur only once, ignoring case.

Use `mode: "oauth"` for interactive upstream authorization. Omitting `issuer`
requires one advertised issuer on the resource origin. Before consent the
portal reads only public resource and issuer metadata without credentials.
The card shows the trusted origin and the exact verified sign-in issuer,
including its path. The portal checks that issuer again before registration
or redirection. If it changes, restart authorization. A saved connection
retains the original issuer for approval and management. Configure a
separate trusted issuer explicitly. Without a client ID, dynamic registration requires
an advertised registration endpoint. A configured `clientId` infers
`preRegistered`. For `registration: "clientMetadata"`, supply the approved
HTTPS document URL as the ID and no secret. Discovery is online. Validation
can only print the exact issuer-specific fallback path for explicit issuers.

Use `mode: "headers"` and either `secretFile` or `secretEnv` for the
complete credential header value.
Reserve `value` for public literals. Never put secrets in tracked files.
Credential files contain printable ASCII with at most one final line ending.
A confidential pre-registered OAuth client or Entra proxy uses exactly one
of `clientSecretFile` and `clientSecretEnv`. Use a bare mounted filename or
the name of a provisioned process variable respectively. Missing inputs fail
closed. Keep values out of commands and logs. Restart to rotate fixed headers.
For a provider client secret rotation, [publish offline](grant-storage.md#publish-a-change)
before restarting, even if the public graph fingerprint is unchanged.
Every backend using that registration must reconnect.
Dynamic registration takes no client credentials.

A fixed credential gives every authorized caller access as the same service
account. Restrict its permissions at the service and set an explicit `allow`
list of original names. For example, [search.json](../config/examples/backends/search.json)
permits `search` and `read` with public names `find__search` and `find__read`.
Replace the sample endpoint with the trusted service before using any real
credential. The portal discovers tools again on each call and sends the
original name only when both the current catalog and policy permit it.
Workloads use fixed or explicitly mapped fields only. The portal does not
acquire backend tokens for them.

Prefer interactive OAuth. The optional `relay` mode is a deliberate
exception to MCP authorization security requirements. It sends a caller-supplied
credential to the configured backend. It cannot detect a caller copying the portal
token into another header. Only enable it with trusted clients and destinations.
Validation warns for each route using it. Inbound Authorization and cookies are
never valid sources. Give each backend a dedicated source header. Fixed fields and
mappings must use distinct destinations.

```json
{
  "mode": "relay",
  "headers": [{ "name": "X-Client", "value": "portal" }],
  "mappings": [
    { "from": "X-Backend-Token", "to": "Authorization", "prefix": "Bearer ", "required": true },
    { "from": "X-Workspace", "to": "X-Site", "required": false }
  ]
}
```

For this mapping, send a separate backend token in `X-Backend-Token`
alongside the portal bearer on every list and call. Omit the Bearer prefix
in that custom header. The portal adds it for the target. An optional
`X-Workspace` is copied unchanged to `X-Site` when present. The client
obtains and renews the token. The portal neither stores nor refreshes it.

Supply a single nonblank printable ASCII value per field, at most 8192
characters including any prefix. Missing required values or malformed
supplied fields (even optional ones) exclude this backend. Commas in
client-supplied values are rejected because a proxy can combine duplicate
header lines with a comma. This also excludes legitimate comma-containing
opaque values. Fixed headers can contain commas.

A backend refusing discovery with 401 or 403 contributes no tools. Check
the backend credentials and list again. If every eligible discovery fails
operationally, retry the list later. A failed or timed-out call may already
have executed. Check its effect before considering another call. The portal
never retries tool execution after a failure, cancellation or uncertain
outcome. Only a complete, matching MCP success response can request a
[continuation](#tool-call-continuations).

For MCP 2026-07-28 tool calls, send the matching `Mcp-Param-*` header for
each annotated argument with a non-null value. Use the
[Streamable HTTP encoding rules](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http#value-encoding)
for values that cannot be represented directly. The portal returns HTTP
400 and JSON-RPC code `-32020` for header mismatches before tool execution.
List tools again to check the current schema. A tool with header annotations
outside a chain of `properties` entries is excluded.

## HTTP hooks for tool calls

Omit `hooks` for no hook traffic. Only a backend file can set it, at the
same level as `endpoint`. Choose at least one of `before` and `after`.
Try the [before-only](../config/examples/hooks/before/backends/search.json),
[after-only](../config/examples/hooks/after/backends/search.json) or
[combined](../config/examples/hooks/both/backends/search.json) example.
In a temporary copy of the default graph, replace `backends/search.json`
with one of those files and [validate](#validate-a-deployment).
Replace the placeholder URLs with your trusted services before use.

**Check the disclosure first.** Each stage sends an HTTPS JSON POST for
every authorized `tools/call` round across all portals and connection
names mapped to this backend. The hook receives potentially sensitive
business data. Review its ownership, access controls, retention and logging.
The gateway supplies no credentials to the service. Enforce access at
the network boundary. Protect the hook against calls from other sources.
Use a canonical HTTPS URL without user info, query or fragment. The
backend’s `allowPrivate` (default false) also applies to each hook.
Each connection checks resolved addresses. Loopback and metadata addresses
remain blocked. Redirects and retries are disabled.

The gateway checks access, discovers the tool and verifies request headers
before calling a before hook. It rechecks authority, credentials and the
deadline after waiting. Hooks cannot grant access, rewrite the call or
change its destination. Authentication, token exchange, browser actions,
negotiation, discovery and listing never invoke hooks.

| Field in both requests | Meaning |
| --- | --- |
| `id` | Fresh backend dispatch ID as a string. Pair the two stages by this ID. Each continuation gets a new ID. |
| `portalId`, `backendId` | Configured IDs for this dispatch. |
| `tool` | Original tool name without the public prefix. |
| `arguments` | Tool arguments as a JSON object, or `{}` when absent. |

For example, the before service could receive this request.

```text
{
  "id": "0ccddb6ae94e41eb9bf584e65bbe0534",
  "portalId": "east",
  "backendId": "search",
  "tool": "search",
  "arguments": {"q": "guide"}
}
```

Only the after hook receives `response`, before any output is released or
continuation processed. A lost or uncorrelated response produces no after
request. The gateway sends one of these shapes.

| Backend outcome | `response` |
| --- | --- |
| Success | Decoded `content` array and `structuredContent` when present. |
| Malformed tool result, tool failure or complete correlated JSON-RPC error, including on non-2xx | `{"isError":true}` without error content, code or diagnostics. |
| Input or state needed | `{"resultType":"input_required"}` only. |

For a successful search, the after service receives the same fields
plus, for example, `"response":{"content":[{"type":"text","text":"One match"}],"structuredContent":{"count":1}}`.

With an after hook, the gateway checks tool output against the negotiated
backend protocol. Both versions support text, image, audio, resource links
and embedded resources in tool results. The service receives no MCP
`_meta` from the result, blocks or embedded resources. A null item,
sampling-only block or missing required content field fails the call
even if the service allows the error response.

When present, `structuredContent` must be an object on
[2025-11-25](https://modelcontextprotocol.io/specification/2025-11-25/schema#calltoolresult).
On [2026-07-28](https://modelcontextprotocol.io/specification/2026-07-28/schema#calltoolresult)
the hook receives any JSON value, including explicit `null`. Omitted
output stays absent. Business fields named `_meta` inside that value
remain intact. This check covers the protocol shape, without validating
the tool’s own output schema.

The gateway excludes protocol metadata, inbound headers, cookies, credentials,
continuation state, prompts and form responses. Treat the arguments and
successful output themselves as unredacted. A tool can include sensitive
values in its business data. Never put secrets in these fields.

To allow, reply with HTTP 2xx and `{"success":true}`. To deny, return
`{"success":false,"message":"Export is restricted."}`. Send a single
UTF-8 JSON object with no duplicate or extra fields. Use a boolean for
`success`. A message is required for denial and optional for success.
A valid denial message reaches the client even on non-2xx. **Only send
client-safe wording.** The gateway can check only syntax. Use
1–256 characters with at least one letter or digit. In addition to
letters and digits, use ordinary spaces, commas, exclamation marks,
question marks, apostrophes, parentheses, hyphens and periods at the
end of a word. Avoid sensitive details, links, instructions to retry
and claims about whether a change was committed.

Each reply body is limited to 8 KiB and consumes the original `limits.maxTotalResponseSize`.
The original `limits.operationTimeout` and cancellation apply throughout both stages
and all rounds. Budget for the extra TLS connections and service latency.
Invalid or oversized replies, non-2xx, timeouts and transport errors stop
progress. A before failure prevents that dispatch. An after failure
withholds the entire result and any next step. See [client errors](client-verification.md#investigate-a-hook-error)
and [telemetry](telemetry.md#interpret-the-signals).

Apply changes through a coordinated restart. For active assignments on a
shared database, [publish offline](grant-storage.md#publish-a-change)
and renew affected approvals. Each hook change retires obsolete
continuations and pending consent. A hook-only edit preserves compatible
provider grants.

## Tool call continuations

A 2026-07-28 backend can use [multi round-trip requests](https://modelcontextprotocol.io/specification/2026-07-28/basic/patterns/mrtr)
during `tools/call`. For `input_required` with only `requestState`, the portal
immediately sends the next request, even when the caller uses an older
protocol. Each step repeats authenticated discovery and tool checks.
Older backends can serve ordinary calls only.

For client input, both peers must use 2026-07-28. The client must advertise
`elicitation.form` or `elicitation: {}` on every step. Either bearer type
works when the deployment has the [shared database and key ring](grant-storage.md).
Direct-only deployments support immediate continuations only. The portal
offers form elicitation for non-sensitive data. URL prompts, roots and
sampling are unsupported. Connect only trusted backends. Check the backend
code shown with each prompt and decline suspicious requests. Never enter
passwords, tokens, API keys or payment details. Filtering common credential
labels cannot detect all misleading prompts.

Forms support up to 64 fields and a 64 KiB serialized flat schema with
strings, numbers, integers, booleans and single or multi-select enums
of up to 256 choices. Messages may contain up to 4096 characters.
Review every answer before submitting. Send the original tool, arguments,
parameter headers and mapped credentials again with a fresh request ID.
Echo the opaque portal `requestState` once. Supply an `inputResponses` entry
under each returned key with `accept` and valid content, `decline` or `cancel`.
A prompt cancellation is a typed answer. Aborting the HTTP operation stops
processing. Each response map belongs to this step alone. The gateway
restores the original backend keys and echoes only the most recent backend
state, when present. A replica change does not require starting over.

Set these optional fields in `continuations` in `defaults.json` or override
either in a backend file.

| Setting | Default | Range | Counts |
| --- | ---: | ---: | --- |
| `maxRounds` | 4 | 1–32 | Additional calls after the first dispatch |
| `maxInputs` | 16 | 1–256 | Individual requested inputs across all rounds |

The backend `limits.operationTimeout` starts before credential selection. It covers grant
lookups, discovery, dispatch and all continuations, including time spent
waiting for the user. The original `limits.maxTotalResponseSize` counts all backend response
bytes including repeated negotiation, lists, hook replies and results. Neither budget
resets on another request or replica. Each individual HTTP exchange also
has a [60-second host ceiling](capacity.md#replica-local-admission).
Portal handles expire within ten minutes and before caller authority or
the operation deadline can be exceeded. Allow enough time for user input
when configuring interactive tools. Use the `Continuation`, `ContinuationStore`
and `ContinuationLimit` operations in [telemetry](telemetry.md) to diagnose
rounds, storage and limit failures without exposing prompts or answers.

## Catalog limits and paging

The portal lists tools in ordinal order by public name. It excludes names
that are empty, contain characters outside ASCII letters, digits, dot, dash
and underscore, or exceed 128 characters including the effective prefix and `__` separator.
If a backend repeats a name, all copies from that backend are excluded.
Patterns match the whole original name with case preserved. A `*` matches zero or more characters and a `?` matches one. Every other character is literal.
For two OAuth accounts under one trusted backend, select separate
[connection names and prefixes](#portal-mappings), as in the
[two-account example](../README.md#choose-the-tools-for-each-portal).
Users choose the account at sign-in. Names alone do not guarantee different
accounts. Use separate backend definitions and IDs when destinations, trust
settings, provider registrations or header credentials must be independent.
Assign each mapping only to the intended portals.

Each list request runs up to four backend discoveries concurrently for up to
30 seconds in total. Each backend also has its own `limits.operationTimeout`, `maxPages`,
`limits.maxTotalResponseSize` and `maxTools` settings. The byte limit covers backend responses
including negotiation. The tool count includes excluded tools. The total
budget for pages, bytes and tools is the sum of the assigned backend limits.
These limits apply per request on one replica. Concurrent requests and other
replicas have separate budgets. Requests on the same host also share
[admission limits](capacity.md#replica-local-admission), including a limit
of 16 active operations per backend ID.

A backend exceeding a limit or repeating a cursor loses its entire contribution.
Healthy backends can still return tools, including an empty list. A recent
operational discovery failure triggers a generic warning for two minutes on
that replica's connections page for this portal. See `BackendDiscovery` outcomes
in [telemetry](telemetry.md) to compare replicas.

Each page contains up to 100 tools. Pass `nextCursor` unchanged as `cursor`
on the next list request within two minutes. The portal repeats authorization
and discovery on every page. After a change to the portal, caller, client,
policy, effective credentials or catalog, start a fresh list without a cursor.
No prior list is required to call a tool.

Replicas must share ASP.NET Core Data Protection keys to accept one another's
cursors. Interactive deployments already share the protected key ring in
PostgreSQL. For direct-only replicas use the same application path and a
shared, access-controlled, encrypted volume for the ASP.NET Core key ring.
With isolated or ephemeral keys, a replica change or restart can require a
fresh list.

## OpenShift file mounts

For the complete [versioned OpenShift deployment](deployment.md#openshift),
including ingress, maintenance Jobs and rotation, use the root Kustomization.
The following fragment illustrates just the empty-backend case.

This [mount example](openshift-mounts.yaml) uses the normal image with
[projected volumes](https://kubernetes.io/docs/concepts/storage/projected-volumes/).
It shows the file wiring only. Use an existing namespace with an approved
[OpenShift External Secrets Operator](https://docs.redhat.com/en/documentation/openshift_container_platform/4.22/html/security_and_compliance/external-secrets-operator-for-red-hat-openshift)
and a namespaced [Vault SecretStore](https://external-secrets.io/latest/provider/hashicorp-vault/)
named `portal-vault` authorized to read the portal's KV path.

1. Prepare an immutable revision of the nonsecret graph. The example uses
   the local filenames, an Entra file whose `proxy.clientSecretFile` is
   `entra_proxy_secret` and an empty backend list. Substitute the deployment
   origin and exact ingress trust settings. Set `graph` to its source directory.

   ```sh
   oc create configmap mcpgateway-graph-v1 \
     --from-file="$graph/defaults.json" \
     --from-file=entra-local.json="$graph/entra/local.json" \
     --from-file="$graph/clients/cli.json" \
     --from-file="$graph/policies/local.json" \
     --from-file="$graph/portals/cloudflare-mcp.json" \
     --from-literal=empty=
   ```

   The `empty` key projects as `backends/.gitkeep` to create the required
   directory. Add separate keys and item paths for additional JSON files.
2. Apply the first document as an [ExternalSecret](https://external-secrets.io/latest/api/externalsecret/).
   Vault KV entry `mcpgateway/portal` holds text properties `proxy` and
   `database` and Base64-encoded passwordless PKCS#12 properties `signing`
   and `encryption`. The operator decodes the latter into binary files.
   Wait for `oc wait --for=condition=Ready externalsecret/mcpgateway-portal`.
   Its target Secret `mcpgateway-portal-files` supplies exactly the four
   filenames listed in the manifest. Workload credentials stay with the client.
3. Merge the second document into the Deployment pod template. Validate
   the candidate revision with the same image, UID, environment and read-only
   mounts. For example, inside a validation container in `/app`, these
   commands select the same paths. Omit `--validate` for ordinary startup.

   ```sh
   export ConfigDirectory=/etc/mcpgateway/graph
   export SecretDirectory=/var/run/mcpgateway/credentials
   dotnet MCPGateway.Portal.Host.dll --validate
   dotnet MCPGateway.Portal.Host.dll --validate --ConfigDirectory /etc/mcpgateway/graph --SecretDirectory /var/run/mcpgateway/credentials
   ```

4. Use a new versioned ConfigMap name for a changed graph. For credential
   rotation, verify the expected Secret revision has synced first. Restart
   for unchanged bindings after validation with `oc rollout restart deployment/mcpgateway` and check
   `oc rollout status deployment/mcpgateway` and readiness. Mounted updates
   alone do not reload the startup snapshot. Drain previous replicas first
   for sensitive changes. For binding changes, stop all writers first and
   run the [offline commands](grant-storage.md#publish-a-change) in a one-off
   pod with the intended image, mounts and primary before scaling back up.
   Follow the [shared key and database rollout](interactive.md#shared-state-and-rollout).

## Selectable connections

Keep a string `connection` for administrator-assigned names. For an
interactive portal and OAuth backend, replace the fixed assignment with
a [choice mapping](../config/examples/selectable/portals/cloudflare-mcp.json).
Its `connection.id` must stay unique in that portal even if the prefix changes.
Require exactly one of `allNames: true` or a nonempty `names` list.
Names are case-sensitive, 1–64 ASCII letters, digits, underscores or
hyphens, beginning with a letter or digit. The policy covers reuse
and creation. Prefix and tool filters still apply separately.

To let users type a new name, set `connection.allowCreate` to true and
set [maxUserConnections](../config/examples/selectable/backends/issues.json)
on the backend to an integer from 1 through 2147483647. There is no
default cap and creation is off by default. For a test graph, copy
`config/examples/local` to an isolated directory and overlay the contents
of `config/examples/selectable`. Supply the local synthetic validation
credentials. The first mapping permits creation, the second only reuse
of work and default. Each name can serve only one mapping per portal and
owner. A fixed name is reserved across portals.

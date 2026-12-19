# SPEC — MCPKoskino

> Current requirements and design decisions for MCPKoskino. Change agreed requirements here before affected implementation. Git records history. MILESTONES.md tracks progress only.

## Purpose and scope

MCPKoskino gives an MCP client one HTTPS endpoint per portal. The request subdomain selects the portal. A portal exposes a policy-controlled union of tools from its configured MCP servers. Users can connect any subset of OAuth backends, keep those connections across portal logouts and manage them on their next visit. Claude Code, Codex and independent agent frameworks should work through standard protocol features.

Build a modular .NET 11 monorepo rooted at `MCPKoskino`. Keep the connection flow accessible, with a minimal presentation through M14. M15 gives every portal screen a [distinct illustrated design](#animated-portal-screens). M16 delivers the [illustrated README and operator runbook](#readme-and-operator-runbook) for the finished product. Prioritize predictable authorization, credential isolation, operability and scale.

Release one covers tools over Streamable HTTP on both sides, including interoperability tests with older compatible MCP clients. Support delegated Entra users, agents acting for users and app-only workloads. A portal can serve one tenant or an explicit set of tenants. Release acceptance requires an interactive [Cloudflare API MCP connection](#live-backend-acceptance) with an account independent of Entra. Keep the Atlassian v2 integration as an optional example.

**Agreed authentication architecture A.** MCPKoskino is an OAuth proxy for interactive clients. Entra authenticates the user. MCPKoskino runs the backend connection wizard and issues opaque reference access tokens. The same portal also accepts direct Entra access JWTs for delegated and app-only callers. Both paths use the same portal authorization rules.

## Structure and components

Start with one horizontally replicated ASP.NET Core deployment. The portal terminates MCP as a server and makes independent MCP client requests to backends. It must understand tool names, capabilities, credentials and errors on each side. A transparent HTTP reverse proxy cannot enforce that contract.

| Location under src/ | Responsibility |
| --- | --- |
| `Hosts/MCPKoskino.Portal.Host` | Composition, Kestrel, routes, authentication schemes, server-rendered pages and their assets, health and shutdown. Keep executable entry points under Hosts. |
| `Libraries/MCPKoskino.Core` | Portal, principal, backend, grant and tool identifiers, policy decisions and contracts. Independent of HTTP, SDK and persistence types. |
| `Libraries/MCPKoskino.Configuration` | Strict JSON contracts, defaults, validation, secret references and immutable portal lookup. |
| `Libraries/MCPKoskino.Identity` | Entra validation, portal authorization and browser-to-caller binding. |
| `Libraries/MCPKoskino.OAuth` | Client-facing authorization server, registration, PKCE, reference token validation, persistence and revocation. |
| `Libraries/MCPKoskino.Connections` | Sequential linking, consent, credential selection, expiry and refresh rules. |
| Backend storage adapter under `Libraries/` | Implement `IGrantStore` in PostgreSQL for protected grants, permissions, one-use state, atomic transitions and cleanup. |
| `Libraries/MCPKoskino.Gateway` | MCP server handlers, catalog composition, paging, dispatch and errors. |
| `Libraries/MCPKoskino.Backends` | Outbound MCP and OAuth clients, guarded HTTP transport and header mapping. |
| `Libraries/MCPKoskino.Observability` | Shared event definitions, safe logging, instrumentation and export. |

Introduce libraries as capabilities land. Application logic depends on small contracts, adapters implement them and the host wires them together. Keep tests under `tests/`, non-secret examples under `config/examples/` and operator/client guidance under `docs/`. Split deployment only when an independent scaling or trust boundary justifies it.

## Dependencies

Pin and check these starting versions together during implementation. Prefer framework facilities where they already meet the contract.

| Area | Selection and reason |
| --- | --- |
| Runtime | [SDK 11.0.101 and ASP.NET Core 11.0.1](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) or newer supported 11.x patches. Target `net11.0`. Use `global.json`, one `.slnx` and central NuGet versions. A preview SDK does not meet this baseline. |
| Protocol | Official [C# SDK](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.5.0) `ModelContextProtocol.AspNetCore` and `ModelContextProtocol` 2.5.x. Use dynamic list/call handlers and typed clients. Verify SDK behavior against wire fixtures before committing to transport options. |
| HTTP and configuration | Kestrel, minimal APIs, Razor Pages, System.Text.Json, options validation, TimeProvider, IHttpClientFactory, ASP.NET rate limiting. `Microsoft.Extensions.Http.Resilience` 11.x for explicit timeouts and circuit breakers. Disable automatic replay of calls. |
| Entra and protection | `Microsoft.Identity.Web` 4.19.x with ASP.NET Core 11.x JWT bearer, OIDC, cookies, authorization and Data Protection. Use supported library validation and independent authentication schemes. Evaluate the SDK OAuth client against the need for resumable browser callbacks and external token storage. |
| OAuth proxy | [OpenIddict](https://documentation.openiddict.com/configuration/token-storage.html) 7.10.x with ASP.NET Core server and validation integration. Keep token storage enabled. The shared store uses [OpenIddict.EntityFrameworkCore](https://documentation.openiddict.com/integrations/entity-framework-core.html), EF Core 11 and [Npgsql](https://www.npgsql.org/efcore/) 11 with PostgreSQL. Verify package compatibility during implementation. |
| Backend state | Use PostgreSQL as the only shared store. Reuse the OAuth deployment’s EF Core and Npgsql stack and database with a separate `backend_auth` schema. This removes a service and secret while coupling capacity and failure recovery across both workloads. |
| Portal illustrations (M15) | Package a versioned Rive web runtime and original MCPKoskino `.riv` artwork with the image. Verify the supported export path, runtime compatibility, licenses and distribution rights. Use the [Rive CLI](https://rive.app/docs/cli/overview) for local builds and previews. Check the [publishing terms](https://rive.app/pricing) separately before shipping. |
| Observability | `Serilog.AspNetCore` 11.x, `Serilog.Sinks.Console` 6.x, `Serilog.Sinks.OpenTelemetry` 4.x if exporting logs directly. OpenTelemetry.Extensions.Hosting, Instrumentation.AspNetCore, Instrumentation.Http and Exporter.OpenTelemetryProtocol 1.22.x. |
| Verification | `xunit.v3` 4.x, `Microsoft.AspNetCore.Mvc.Testing` 11.x, `Testcontainers.PostgreSql` 4.17.x on Docker/Colima and Microsoft.Playwright 1.x for browser flows. Run real Kestrel for transport and replica tests. |

## System interactions

### Configuration and routing

- `defaults.json` supplies shared backend settings such as session cap, storage TTL, timeout, catalog limits and [continuation limits](#tool-call-continuations). `backends/<id>.json` defines **one backend** with stable ID, public tool code, exact endpoint, auth configuration, tool rules and explicit overrides. `policies/<id>.json` defines a reusable Entra access policy. `portals/<id>.json` maps exact public hostnames to canonical origins, trusted API registrations, a policy ID and an ordered list of backend IDs. Multiple portals can reference one definition without sharing user grants. Multiple backend IDs can target the same MCP endpoint with distinct codes, settings, credentials and tool policies. Keep authorization and grants separate for each portal and backend ID.
- Inherit omitted scalar defaults. Replace lists as units, reject ambiguous nulls, never merge credentials across auth modes. Keep credentials out of tracked JSON. Fixed header values may be nonsecret literals or references to runtime secrets. Require references for secrets. Publish a schema, sanitized examples and a validation command using the same loader as startup.
- Reject unknown or duplicate fields, unresolved references, ambiguous host or tool codes, unsafe URLs or header combinations, impossible policy combinations and nonpositive durations. Validate the entire graph before readiness. Version the JSON files and restart the host to apply changes. Prevent mixed policy versions serving traffic during a security-sensitive cutover. Invalidate affected grants and cached state if the destination, OAuth identity or trust settings change.
- At startup and with `--validate`, resolve `ConfigDirectory` and `SecretDirectory` independently. Explicit command-line options take precedence over the same named environment variables, which override the respective defaults of `config` relative to the working directory and `/run/secrets`. Use the selected read-only roots for the entire graph and all referenced and shared OAuth credentials. Support arbitrary mount locations, including projected volumes. Missing required inputs fail validation and readiness without falling back to another profile. The application has no home-directory convention. Apply path, JSON and secret changes on restart.
- Derive public URLs only from configured origins. Trust forwarded host and scheme only from configured ingress proxies. Reject unknown hosts before discovery and authentication. Require HTTPS, validate Origin when present and reject invalid origins with 403. Restrict outbound destinations including metadata, token and redirect targets. Check resolved addresses at connection time, explicitly authorize private services, block metadata endpoints and do not follow arbitrary redirects. Never let a tool argument select a transport destination.

#### Configuration authoring

Make it easy to create or edit version 1 configuration using the [examples](config/examples/) and local JSON Schemas. Reuse the definitions in [config/schema.json](config/schema.json) for defaults, backends, policies and portals. An editor should offer fields and valid choices for the intended file kind, explain defaults, inheritance and secret references, and flag structural errors while typing.

Associate every shipped example with its file kind outside the application JSON. Document how to use the same local schemas for new and copied files, including in an operator's own directory outside the checkout. Schema resolution must work offline. Keep examples sanitized and directly usable without adding or stripping editor metadata. Preserve strict loading and the version 1 contract.

Keep schema constraints aligned with the loader for the rules they express. Explain when to run `--validate` against the assembled graph. It remains authoritative for duplicate fields, filenames, cross-file references, effective settings, safety checks and mounted secrets.

### Deployment

- Use the same image and JSON contracts locally and on OpenShift. A Docker Compose setup must start the host, one PostgreSQL service for OpenIddict and backend grants, and local dependencies with mounted config and secret files, without an installed SDK, Kubernetes or cloud secret provider. Provide a controlled provider setup and a separate live profile with documented HTTPS, DNS and callback prerequisites. Keep live credentials outside the checkout.
- Provide a local-only Docker Compose setup on Colima for interactive portal `atlassian-mcp` at `https://atlassian-mcp.mcpkoskino.test/mcp`. Its Entra web callback is `https://atlassian-mcp.mcpkoskino.test/signin-entra/atlassian-mcp`. Resolve the hostname to loopback and serve HTTPS with a trusted development certificate for that name. Keep the stack private and preserve host, Origin and forwarding checks. Document repeatable setup, validation and teardown, including how to undo only the local resolution and trust changes made for this setup. Use synthetic examples and keep tenant-specific configuration, secrets and private keys outside the checkout. The empty catalog must be testable locally without a live tenant or backend connection.
- Target OpenShift with an [arbitrary-UID compatible image](https://docs.redhat.com/en/documentation/openshift_container_platform/4.18/html/images/creating-images), unprivileged ports, TLS Route, Service, Deployment, probes, resource settings and graceful shutdown. Mount versioned JSON from ConfigMaps and credential files from Secrets synchronized by [External Secrets Operator](https://external-secrets.io/latest/api/externalsecret/). Show how a Vault-backed `ExternalSecret` populates a Secret, how its keys map to mounted files and how the two path settings select the mounts independently of any home directory. Document protected key-ring persistence across replicas, migrations for both storage areas, rotations, rollout and [restore safeguards](#postgresql-grants-and-lifetime). No platform-specific secret API in application libraries. Test the same logical configuration under both deployment profiles.

#### Private local environment

Local development tooling defaults to `~/.mcpkoskino/environments/local/` for the normal deployment. One environment can contain multiple portals, policies and backends. Its initial layout is

```text
config/
  defaults.json
  policies/
  portals/
  backends/
secrets/
  entra_proxy_secret
  postgres_password
  oauth_database
  oauth_signing.pfx
  oauth_encryption.pfx
client-secrets/
  entra_test_workload_secret
```

- Migrate the existing private `~/.mcpkoskino/atlassian-mcp-live/` profile without replacing its graph with examples. Preserve the configured portals, registrations, policies, backend definitions and assignments, including empty directories and lists. Update the local proxy secret filename and corresponding references from `proxy_secret` to `entra_proxy_secret`. Preserve existing credentials and unrelated state, leave a recovery path and never overwrite conflicting data on migration or retry.
- Provide commands to save the Entra proxy and test workload secrets privately without echoing them or placing real values in command arguments, history, environment variables, logs or the checkout. Mount only each service's required files read-only. Only the client uses the workload secret. Keep `client-secrets/` outside every portal mount. Interactive backend storage reuses the portal’s `oauth_database` file and protected shared key ring. Preserve existing mounts. Require no separate grant-store credential.
- Allow environment overrides for local paths in the scripts and Compose. Document precedence and distinguish host source paths from container mount locations. Keep the synthetic provider, its credentials and tests isolated from the normal project and its files. Preserve the existing development TLS reuse, trust and teardown behavior.

### Catalog and invocation

- Route `https://<portal>/mcp` to an independently authorized, stateless HTTP entry point. Target [MCP 2026-07-28](https://modelcontextprotocol.io/docs/2026-07-28/learn/versioning) including `server/discover` and per-request metadata. Test the 2025-11-25 handshake on the same endpoint. Negotiate each backend independently. Honor [Streamable HTTP](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http) media types, request headers, cancellation and errors. Advertise only supported capabilities. No reliance on sticky sessions, server push or a client always calling discovery first.
- Resolve portal, authenticate, authorize, then select eligible backends **on every list and call**. Fetch backend pages concurrently within bounded limits. Only include tools returned for the caller's effective credentials. Apply exact case-sensitive allow and deny rules to original names. Deny unlisted tools unless the operator explicitly allows all. Deny wins. A new upstream tool must never bypass a restrictive allowlist.
- Publish `<code>__<originalName>` with a unique, stable code that excludes the delimiter, for example `git__search`. Preserve valid tool schemas, descriptions, annotations and structured results. Treat upstream metadata as untrusted. Enforce [MCP tool constraints](https://modelcontextprotocol.io/specification/2026-07-28/server/tools), including header annotations. Exclude ambiguous, invalid or oversized names with safe diagnostics. Never truncate two tools to the same name.
- Order by public name. Bound total fetch time, pages, bytes and tool count. Detect cursor loops. Use opaque tamper-protected, short-lived cursors bound to portal, caller, client, policy and effective catalog. Reject stale or foreign cursors and require a fresh list. Never put credential values in a cursor or shared catalog. A fresh list reflects changed eligibility even without change notifications.
- Resolve an exact allowed mapping before dispatch, including on a direct call with no preceding list. Do not trust a prefix alone. Recheck backend access, restore the original tool name and reconstruct the outbound MCP headers from the validated request. Forward only to that backend. Propagate deadlines and cancellation. Never automatically retry a dispatched tool after a transport failure, dropped response, timeout, cancellation, ambiguous outcome, refresh, backend refusal or other error. Only an explicit protocol continuation can authorize another dispatch for that call.
- Connected backends can contribute zero tools. A skipped backend contributes none. An unavailable backend should not block healthy ones. Distinguish an empty authorized catalog from an outage. Return healthy results and surface degradation on the connections page and in telemetry. If every eligible discovery fails operationally, return a retryable failure. Never label an outage as a logout.

#### Tool call continuations

Support [MCP 2026-07-28 multi round-trip requests](https://modelcontextprotocol.io/specification/2026-07-28/basic/patterns/mrtr) for `tools/call`. A continuation advances one logical operation. It grants no permission to replay any failed exchange.

- Require a complete, correlated success response with `result.resultType` equal to `input_required` on a backend protocol supporting it. Require `requestState`, `inputRequests` or both. Never infer continuation from tool content, errors, incomplete streams, discovery or listing.
- Continue immediately for state alone. For requested inputs, with or without state, validate the entire map and collect the corresponding [typed responses](https://modelcontextprotocol.io/specification/2026-07-28/schema) under the same unique keys before proceeding. Advertise only input capabilities the gateway can safely fulfill for this caller and protocol. Require compatible client capabilities for client-assisted inputs. Never invent answers, silently drop unsupported requests or assume older clients support interaction.
- Send one next request per valid step to the same backend with the original method, tool and arguments, a fresh JSON-RPC ID, required `_meta` and reconstructed headers. Set `params.inputResponses` only for the current inputs. Echo the exact opaque `requestState` string only when supplied in the immediately preceding result. Never interpret it or carry old fields forward.
- Keep backend state private to this operation. If the caller must resume it, issue short-lived, integrity-protected portal state bound to the principal, verified client, portal, backend ID and configuration, policy, credential binding, tool, arguments and round. Enforce single consumption across replicas. Never accept caller-supplied backend state or transfer inputs to another call, even at the same endpoint. Recheck caller authority, current policy, exact tool mapping, credentials and any required grant and consent before each dispatch.
- Inherit bounded continuation settings automatically from shared defaults with independent per-backend overrides. Start with **4** continuation rounds after the initial dispatch and **16** total requested inputs per logical call ([D025](DECISIONS.md), pending user review). Validate limits in the schema and loader. Preserve the original `timeout` and `maxBytes` budgets across discovery, dispatch and all rounds, including time spent waiting for input. A new request or replica cannot reset counters or deadlines. Stop safely on malformed, unsupported, stale, unauthorized, cancelled or over-budget interactions. Return sanitized errors when possible and never send a further tool request on failure.

### Backend authentication modes

| Mode | Eligible for listing and calls | Credential handling |
| --- | --- | --- |
| Interactive OAuth | A usable backend grant plus permission for this client | MCPKoskino obtains its own backend access token and injects it only for the bound backend. Refresh if eligible. |
| Fixed headers | The portal permits access, required settings resolve and the backend accepts discovery | Support arbitrary configured application headers and values, including Authorization schemes and secret references. A shared service credential gives callers the service account's authority. Apply the same tool policy to calls and lists. |
| Explicit request headers | Every required value is present and safe to transmit for this request and the backend accepts it | Select exact source and destination names per backend. Copy the opaque value unchanged or apply a fixed prefix. No implicit forwarding, parsing of credential contents, storage or refresh. |

Construct a fresh outbound request with no ambient cookies or inherited default credentials. Reject duplicate values, control characters, oversized values, header collisions, hop-by-hop fields and attempts to take over Host, forwarding, protocol or tracing headers. Inbound Authorization and cookies cannot be mapped. Do not mix credential sources for the same destination. Do not forward backend cookies, challenges, sensitive response headers or raw provider errors to the client.

Required compatibility case — a client obtains a separate OAuth token for a backend and supplies it in a dedicated custom header alongside its MCPKoskino reference token or direct Entra JWT. Permit an explicit per-backend opaque mapping such as the following. The recipient validates the credential. The client owns its acquisition, renewal and resubmission for both list and call. Fixed headers and mappings may coexist on distinct destinations.

```json
{
  "mode": "opaqueHeaderRelay",
  "mappings": [
    { "from": "X-Backend-Token", "to": "Authorization", "prefix": "Bearer ", "required": true },
    { "from": "X-Workspace", "to": "X-Site", "required": false }
  ]
}
```

Relaying client-acquired OAuth access tokens is a deliberate exception to [MCP authorization security requirements](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/security-considerations). Keep this mode off by default, describe the risk in the schema and operator guide and flag enabled routes in validation output without printing values. Never advertise this mode as standards compliant. Never source the portal bearer for relay. An opaque mapper cannot detect a client duplicating credentials in other headers. Only send mapped values to the explicitly bound MCP endpoint, never to discovery, registration, token or redirect endpoints outside it. Prevent accidental reuse of one credential header across multiple backend destinations on a portal. Prefer independently obtained server-side grants for the standard path.

### Live backend acceptance

Use the [Cloudflare API MCP server](https://developers.cloudflare.com/agents/model-context-protocol/cloudflare/servers-for-cloudflare/) at `https://mcp.cloudflare.com/mcp` with backend ID `cloudflare`. Initially reuse portal `atlassian-mcp` and its [local HTTPS origin and Entra registration](#deployment) unchanged. Register the separate backend callback `https://atlassian-mcp.mcpkoskino.test/signin-backend/cloudflare`. The user signs into their personal Cloudflare account through interactive OAuth independently of Entra.

- Check the [path-specific resource metadata](https://mcp.cloudflare.com/.well-known/oauth-protected-resource/mcp) and validate the [authorization server](https://mcp.cloudflare.com/.well-known/oauth-authorization-server) with exact issuer `https://mcp.cloudflare.com`. Verify public dynamic registration, callback acceptance, S256, response issuer and resource binding.
- Select the minimum permissions at consent. Use only `user:read` and `account:read` for resource access. Allow explicitly configured `offline_access` only when needed for refresh and advertised by the authorization server. [MCP refresh guidance](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization#refresh-tokens) treats it separately from resource permissions. Do not require it in protected resource metadata. Verify refresh when granted and support reconnection if withheld.
- Initially allow exactly `whoami`, `search` and `docs` by original name. Deny `execute` and every other tool on both list and call. This excludes general Cloudflare API execution. Require a real filtered list and a successful permitted read-only call through the portal. Keep account identifiers, personal data and tool output out of logs, telemetry and recorded evidence.

Retain the [Atlassian v2 example and verification history](docs/atlassian.md) for `https://mcp.atlassian.com/v2/mcp`. Use its [resource-specific metadata](https://mcp.atlassian.com/.well-known/oauth-protected-resource/v2/mcp) and the advertised issuer. The origin-level legacy authorization metadata describes another endpoint. Respect [site and redirect restrictions](https://support.atlassian.com/atlassian-ai-gateway/docs/configure-oauth-2-1/). Live Atlassian approval and verification are optional for release.

For local Docker, use dynamic client registration when advertised. Do not assume a publicly reachable client metadata document exists. Support pre-registration or client metadata where available. Protect and reuse any resulting registration credentials across replicas.

Require the returning browser to match the initiating portal principal. Bind the independent backend grant to that principal through the authorization transaction. Do not compare Entra and backend emails, usernames, tenants or subject identifiers. Show the selected provider account and site when reliably available. Replacing it must invalidate prior client approvals for the replaced binding.

### PostgreSQL grants and lifetime

- For portals with interactive authorization and OAuth backends, store grants, per-client permissions and one-use backend authorization state behind `IGrantStore` in `backend_auth`. Manage its migrations and retention independently of OpenIddict sessions. Empty and direct-only deployments need no additional secrets. Keep the existing protected PostgreSQL Data Protection key ring outside this schema.
- Use opaque keys and enforce one current grant per validated issuer environment, principal kind, tenant, object ID, portal ID and backend ID. Different backend IDs sharing an endpoint remain distinct. Check current assignments, policy and the configured destination, identity and trust binding. Record generation, version, account, scopes, protected access and optional refresh tokens, token expiry, original authorization time and absolute deadline. Never persist incoming Entra bearers as backend credentials.
- Bind explicit permissions to the verified client and current grant generation, account and scopes. Atomically consume browser-bound authorization state once before exchange, within ten minutes and before caller authority expires. Commit the result once only while the transaction, binding and expected generation remain valid. Replacement invalidates old approvals and permits only the initiating client. Disconnect atomically removes the grant, permissions and pending actions, including a pending first login. Fence late callbacks and writes even after deletion, cleanup or reconnection. Portal logout cancels associated pending actions while retaining independent valid grants.
- Configure `maxSessionTime` per backend with a **24-hour** default. Fix the absolute deadline at initial successful authorization. Default `storageTtl` to that cap. At each successful credential write store the earliest of write time plus storage TTL, absolute deadline, known grant expiry and access-token expiry when refresh is impossible. A shorter TTL can force earlier reconnection. Reads, approvals, lease changes and cleanup never reset it.
- Enforce expiry on every access and in conditional writes against authoritative PostgreSQL state. An expired row immediately loses authority even if physically present. Recheck before dispatch. Index expiration columns and run a cancellation-aware `BackgroundService` that deletes expired state in bounded batches. Recheck eligibility at deletion so concurrent replicas, renewal and delayed cleanup cannot remove fresh state or restore expired access.
- Require validated access-token expiry or a safe provider-specific validation strategy. Never assume an opaque token is a JWT. Check usability via expiry, supported introspection or authorized discovery and distinguish temporary inability to verify from revocation. Refresh on demand shortly before access expiry or when expired and still refreshable. Never send an expired bearer or use a grant beyond its effective deadline. In-flight calls may finish.
- Atomically claim a per-grant expiring refresh lease with a new fencing token. Waiters re-read the winner. Use short transactions and hold no database locks or transactions during provider calls. Commit refresh results only for the same live generation, expected version and unexpired ownership token. Reject stale successes and failures after lease loss, expiry, disconnect or replacement. Rotate refresh tokens safely and keep the prior token only when permitted. Do not retry an uncertain rotation blindly, including after lease expiry. Require recovery when safe reuse cannot be established.
- Invalidate only the affected generation on `invalid_grant`, definitive revocation, expired nonrefreshable access or hard deadline. Require reconnection and prevent resurrection. Preserve recoverable state on transient provider failures. Backend 403 alone does not establish expiry. Fail dependent operations closed on database or protection failures with no credential fallback or stale replica reads.
- Protect secrets in transit and at rest with restricted PostgreSQL access, authenticated TLS in deployment, purpose- and owner-bound [Data Protection](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-11.0) and shared key rotation. Protect backups too. After restore or failover with possible loss of acknowledged changes, block traffic, stop writers and fence the former primary. Invalidate potentially stale grants, approvals, transactions and leases as well as affected portal sessions, codes and authorizations. Verify invalidation on the authoritative primary before reopening. Require fresh authorization and consent for affected bindings.

## Telemetry

Use Serilog for structured logs and OpenTelemetry for distributed traces and metrics. Export all three signals to an OpenTelemetry Collector over OTLP. Use a single log export path and structured console output for local development. Correlate with trace and span IDs. Export asynchronously with bounded queues and measure drops. Telemetry outages must not block authentication or tool calls.

- Record portal decisions, backend selection, link, skip, disconnect, policy denials, refresh outcomes, timeout and error categories. Trace HTTP, discovery, policy, PostgreSQL, OAuth, list fan-out and call duration. Distinguish OpenIddict and backend storage operations, cleanup batches and backlog, lease contention, continuation rounds and limit failures. Emit request and dependency latency distributions, throughput, active calls, rate limits, catalog failures, refresh contention, expired sessions and reconnect counts.
- Allowlist fields and low-cardinality dimensions such as configured portal and backend IDs, operation and outcome. No user IDs, raw hosts, arbitrary tool arguments or URLs as metric labels. Never export credentials, reference tokens, cookies, JWT claims, authorization codes, state, PKCE material, database payloads, SQL parameters, continuation state, input keys, prompts, responses, request or response bodies, tool arguments or results. Suppress query strings, untrusted baggage, sensitive route values, raw exception data and unsafe SDK diagnostics. Apply before export and cover ingress access logs and failure paths in deployment guidance.
- Liveness measures process health. Readiness reports ability to accept requests safely with valid configuration and critical infrastructure. Isolate individual provider failures. Surface bounded diagnostics without exposing internal addresses or secrets.

## Authentication and authorization

### Front door

- With a known portal and a missing, invalid or expired access token return HTTP 401 and a Bearer `WWW-Authenticate` challenge with `resource_metadata` and required scope. Use `invalid_token` where appropriate. Serve public RFC 9728 metadata at `/.well-known/oauth-protected-resource/mcp` and the origin fallback `/.well-known/oauth-protected-resource`. Identify the exact canonical resource, supported scopes and actual authorization server. Never redirect an MCP request to HTML.
- Advertise MCPKoskino as the interactive authorization server in protected resource metadata. Publish RFC 8414 metadata at `/.well-known/oauth-authorization-server` for the configured issuer with authorization, token and revocation endpoints, S256 and supported client registration methods. Keep issuer and portal resource separately identified. Only advertise capabilities that are implemented. Document independent acquisition of Entra tokens for callers using the direct path.
- Accept one bearer credential per request. Route a supported compact Entra JWT and an opaque MCPKoskino reference to separate validators. Token shape selects a validator only. Reject malformed, conflicting or unrecognized credentials. Never retry a failed validation under the other scheme. Cookies, ID tokens, authorization codes and refresh tokens cannot authorize MCP calls.
- Validate Entra access JWTs using [Microsoft's MCP guidance](https://learn.microsoft.com/en-us/entra/agent-id/secure-mcp-server-with-entra-id) on direct requests and during interactive sign-in. Require trusted signature, issuer, tenant, lifetime, intended resource audience, allowed caller type and API permission before optional filters. Distinguish the canonical HTTPS MCP URL, Entra v2 API application GUID audience and calling application's `azp`. Optional portal audiences narrow the trusted resource registrations. Omission never disables audience validation. Use separate registrations when cross-portal Entra JWT reuse must be impossible.
- Normalize both paths to a verified principal and client context before authorization. Evaluate current policy on every request. Return 403 for insufficient permission and include a scope challenge where appropriate. Apply equivalent policy to browser actions. Direct token acquisition and renewal remain with the client and Entra.

### Reusable Entra policies

A portal references one named policy. A policy can have several complete alternatives, avoiding an unintended combination of tenant A's groups with tenant B's roles. The example uses illustrative identifiers.

```json
{
  "id": "engineering",
  "anyOf": [
    {
      "kind": "delegated",
      "tenants": ["<tenant-a>"],
      "audiences": ["<portal-api-app-id>"],
      "requiredScopes": ["mcp.access"],
      "anyRole": ["Engineer", "Operator"],
      "anyGroup": ["<tenant-a-group-object-id>"]
    },
    {
      "kind": "application",
      "tenants": ["<tenant-a>", "<tenant-b>"],
      "clientIds": ["<workload-app-id>"],
      "anyRole": ["Mcp.Invoke"]
    }
  ]
}
```

- Validate the token against trusted registrations before evaluating alternatives. All conditions in one alternative must pass together. Require explicit tenants and caller kind. An omitted optional filter adds no restriction. An empty list, unknown policy or unknown field is invalid. No matching alternative denies access.
- Use [Entra access token claims](https://learn.microsoft.com/en-us/entra/identity-platform/access-token-claims-reference). Match tenant-specific issuer and `tid`, trusted `aud`, optional calling app `azp`, exact app role values and tenant-scoped group object IDs. Require every configured delegated scope in `scp`. Accept at least one match within each configured role or group set. If both are present require both. Evaluate these constraints on each request. Preserve the distinction between caller app ID and API audience.
- For delegated users require a user identity and API scope. For workloads require positive app-only identification (`idtyp=app` configured on the API registration), verified service principal and application permission in `roles`. Do not infer app-only identity merely from missing scopes. Support existing Entra client-credentials tokens without a browser. Allow app-only callers to use only explicitly permitted fixed or mapped credentials. MCPKoskino must never acquire backend tokens on their behalf or reuse an interactive backend grant for them.
- Group overage can suppress membership claims. Deny a group-dependent alternative whenever Entra omits groups or the token cannot prove the required membership. Never trust a token-supplied lookup URL.

### Interactive authorization and reference tokens

Each interactive portal may configure the Entra API's Application ID URI independently of its canonical MCP URL. Use it only to qualify Entra API scopes. Omission retains the canonical MCP resource as the prefix for existing deployments. Validate the identifier at configuration load. For local development use `api://<API-app-guid>` so the API registration is independent of the local test hostname. The proxy requests delegated scopes such as `api://<API-app-guid>/mcp.access`. Direct clients acquire their own tokens for the API, using its delegated scopes or `api://<API-app-guid>/.default` for client credentials.

The trusted Entra v2 access token audience remains the API application GUID. The identifier grants no additional trust and cannot select a network destination. Keep the portal's HTTPS issuer, discovery, MCP resource binding, client-facing scopes, redirects and authorization checks independent of this setting.

1. Validate the OAuth client, permitted redirect URI, canonical portal resource, requested scopes, state handling and S256 challenge. Bind them to one expiring server-side transaction. Support pre-registration and validated Client ID Metadata Documents for known MCP clients. Verify these methods with actual clients before adding dynamic registration. Restrict metadata retrieval to trusted destinations and enforce redirect ownership.
2. Run an independent [Entra authorization code flow](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow) with its own redirect, state, nonce and PKCE. Redeem the code immediately server-side. Validate the portal API access token, enforce policy and bind the browser to the transaction. Preserve the MCP OAuth client ID separately from the Entra `azp` of the proxy. The policy's `clientIds` filter checks Entra application IDs. Scope backend consent to the actual verified MCP client, using distinct identifiers for direct and proxied clients.
3. Run the sequential connection flow below. Permit skipping every backend. Before completing, recheck transaction ownership, policy and Entra validity. If the transaction or client wait expires, restart authorization safely and retain completed backend grants. Cancellation of the whole login issues no portal code.
4. Return only a new short-lived, single-use MCPKoskino authorization code with the original client state and issuer to the validated callback. Redeem it once at the token endpoint after checking client binding, redirect, resource and verifier. Return an opaque Bearer access token with lifetime and granted scopes. Entra and backend tokens remain server-side throughout this flow. MCPKoskino issues no client-facing JWT.
5. Bind the reference to a server-side session with the principal, verified Entra policy claims and expiry, portal resource, client, scopes and authorization ID. Validate the reference, session status, expiry, resource and current policy on every request, including direct tool calls. Do not equate stored claims with live Entra membership. Portal access ends no later than the Entra access token's expiry. Renewal requires fresh Entra authorization, using single sign-on (SSO) when available. This limit is independent of backend refresh and the backend session cap.

### Authorization storage and revocation

- Share client registrations, authorizations, codes and protected reference token records across replicas. Use OpenIddict with PostgreSQL through EF Core and Npgsql. Protect persisted payloads and share protected signing and encryption credentials across replicas. Keep [backend grants](#postgresql-grants-and-lifetime) independent of the authorization server lifecycle in the shared database. Document schema migrations, retention, key rotation and recovery without restoring revoked sessions.
- Enable both [token entry checks](https://documentation.openiddict.com/configuration/token-storage.html) and [authorization entry checks](https://documentation.openiddict.com/configuration/authorization-storage.html) per request. A committed session revocation must reject the next request on every replica. No stale positive cache or lagging replica may override it. Reject unauthorized revocation attempts. If the authoritative store is unavailable, fail dependent operations closed with a temporary service error. Do not redirect callers into a login loop.
- Portal session logout revokes the associated MCPKoskino authorization and tokens and clears its browser state. Direct Entra JWTs follow their own lifetime. Retaining an independent backend grant after logout must never authorize a disconnected or unapproved client.

### User journey and client consent

1. Run the wizard inside the interactive authorization transaction before issuing the client code. For direct delegated callers provide a stable `/connections` page linked in server instructions and client setup guidance, with [URL elicitation](https://modelcontextprotocol.io/specification/2026-07-28/client/elicitation) when supported and appropriate. Include guidance even for an empty list. App-only callers bypass the wizard.
2. For a separate connections visit, authenticate the browser through Entra OIDC. Bind the interaction to the same tenant, user, portal and verified calling application through a short-lived opaque, one-use transaction initiated from an authenticated request. Recheck API permissions with a portal-scoped access token for the browser flow. For direct clients without URL elicitation, record a bounded pending request on authenticated discovery or listing. After sign-in at the stable page, show only that user's pending clients for this portal. Require explicit selection and confirmation. A manual visit without a linked request can manage existing connections but cannot grant an arbitrary client access. Do not use a client-supplied display name as identity.
3. Display eligible OAuth backends in configuration order. Show connected, needs sign-in, disconnected and temporarily unverifiable states. Offer keep, skip, disconnect or reconnect as applicable. Ask one at a time and allow finishing with none. Explain the effect of replacing a shared grant on other clients. Obtain [per-client consent](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/security-considerations) before third-party redirects and before another client can use a retained grant. Store consent separately for the principal, portal, verified client, backend and authorized scope/account binding. Re-evaluate on replacement, expanded access or revocation.
4. MCPKoskino acts as the backend OAuth client. Allow a configured registration method per provider. Validate server and issuer metadata against the configured trust boundary. Use authorization code with verified PKCE S256, the backend resource indicator on authorization and token requests, minimal scopes, exact redirects and issuer checks. Bind single-use state to initiating browser, principal, portal, client, backend, issuer and current operation. Enforce expiry, CSRF defenses, secure host-only cookies, OIDC nonce, no-store and no-referrer. An aborted or failed connection must not corrupt other grants or authorize the next server silently.
5. On completion, show a summary and guide the user to relist tools or reconnect the client. A stale call to a known permitted tool with lost authorization returns an actionable, sanitized reconnect result or supported URL flow. A denied or unknown tool returns a protocol error without leaking hidden names. Keep backend failures distinct from a portal 401. Never require secrets in chat or tool arguments.
6. On portal sign-out cancel pending actions, apply the session revocation rules above and preserve valid backend grants for the next visit. Disconnecting a backend removes that user's shared grant for that portal and backend across all clients, including local access and refresh tokens and associated client permissions. Prevent stale callbacks from recreating the grant and attempt provider revocation when supported. Distinguish local disconnect from global provider sign-out.

### Animated portal screens

In M15, give every MCPKoskino-owned browser screen a cohesive visual identity with expressive animated illustrations. Give each step its own theme through composition, color, artwork and meaningful motion. Keep typography, navigation, status cues and action placement consistent. Keep the primary decision and its consequences legible at a glance. Include every rendered state of the following flows and reconcile this inventory with the final routes and templates.

- **Connections.** Cover `/connections`, empty and degraded catalogs, pending direct clients and their selection and confirmation, sessions awaiting redemption or active, backend management and session sign-out.
- **Consent.** Cover each sequential backend step for direct and proxy clients. Distinguish disconnected, pending, connected, refreshable, expired and temporarily unverifiable connections. Make it clear when a user can connect, approve an existing grant, keep, skip, replace, withdraw one client's access, disconnect all clients or cancel.
- **Outcomes.** Cover the post-Entra authorization summary and Finish or Cancel, including zero backends, direct completion and relisting, partial success, provider refusal or failure, disconnect and revocation outcomes, sign-out, cancellation and expired or stale request recovery. Preserve external provider and client handoffs. Leave protocol responses, redirects and status-only endpoints intact.

Obtain or author original, purpose-designed Rive artwork for these steps. Ship a real custom `.riv` with working animations. Keep maintainable source, provenance, applicable notices and export instructions. Prefer a supported local workflow. If obtaining a distributable asset requires an unauthorized upload, publication, account action or purchase, report the blocker before that step. A preview, stock sample or static fallback cannot satisfy the animation requirement.

Serve all page resources, including scripts, WASM, fonts and illustration assets, from the portal origin. Pages must make no third-party requests for assets or tracking. Retain the validated OAuth navigations. Keep the server-rendered flow fully usable with JavaScript disabled, during loading and on runtime or asset failure. Honor reduced motion with a static presentation. Preserve keyboard navigation, visible focus, meaningful headings and labels, readable contrast and reflow at mobile widths and zoom. Convey every decision and status in accessible text independent of color or animation.

Preserve [consent and authorization behavior](#user-journey-and-client-consent). Show the portal, verified client, backend ID and code, destination, issuer, scopes and reliable account information where relevant. Keep sensitive data out of illustrations, asset requests and diagnostics. Preserve output encoding, one-use forms, CSRF and browser binding checks, response statuses, cache and referrer protections. Motion must never submit a choice, delay an action or hide destructive effects.

## README and operator runbook

After M15, bring the root `README.md` and linked guidance up to date with the delivered product. Explain who uses it, how to start it, client setup, the browser journey, tested compatibility and limitations. Embed repository-rendered infographics showing both system structure and information flows. Include editable sources, rendering instructions and equivalent text. Label directions and trust boundaries. Trace direct delegated and workload access separately from interactive authorization, reference redemption, per-client consent and backend OAuth. Show policy-filtered listing, calls, continuations, credential destinations, PostgreSQL session and grant lifecycles, refresh, disconnect and logout. Distinguish fixed headers and the optional nonstandard relay and show what telemetry excludes.

Provide a root `RUNBOOK.md` linked from the README. Guide operators from prerequisites through verification and teardown for local Docker Compose, private HTTPS on Colima and OpenShift with a Vault-backed `ExternalSecret`. Explain registrations, callbacks, DNS and TLS, trusted ingress, ConfigMap and Secret mounts, database setup, migrations and shared keys. Include portal, policy and backend onboarding, validation, probes and functional checks, rollout and rollback, rotation, monitoring, troubleshooting and safe recovery after data loss. Separate controlled checks from live checks needing user consent.

Document every supported configuration field, startup option and environment override, including deployment, telemetry, Compose and local tooling. Identify each setting's consumer, name, location, purpose, type, required conditions, default or omission behavior, units, valid values and limits, inheritance and override precedence, secret handling and when changes take effect. Distinguish host paths from container paths and fixed behavior from configurable limits. Include sanitized working examples. Keep credentials, private deployment data and personal identifiers out of all guidance, illustrations and evidence.

## Performance

Plan for parallel replicas behind an HTTPS load balancer with no required affinity. Reuse transports without sharing mutable auth state. Bound work per request, caller, portal and backend. Limit concurrency and fan-out, use end-to-end budgets, return 429 with retry guidance on admission limits, drain on shutdown and isolate slow backends. Specify which limits are replica-local versus fleet-wide. Avoid adding a shared tool cache before measuring the cost of discovery and proving isolation.

Measure a baseline with two replicas, shared PostgreSQL and controlled backends. Run separate cold list, warm list, direct call, mixed identity and simultaneous expiry workloads. Report throughput, p50/p95/p99 latency, proxy overhead versus direct backend, errors, timeouts, memory, CPU, saturation and recovery under failure. Measure combined and separate database load from reference validation, grant checks, refresh and cleanup, including pool waits, contention, cleanup lag, saturation and recovery. Exercise both isolated schema failures and shared database loss. Record hardware, payloads, fan-out and concurrency. No numeric performance threshold applies.

## Verification

- Use `dotnet restore`, `dotnet build --configuration Release --no-restore`, `dotnet test --configuration Release --no-build` and `dotnet format --verify-no-changes --no-restore` against the root solution. Check dependency compatibility and advisories. Keep local verification reproducible on Docker through Colima.
- Combine deterministic clock and policy tests, real PostgreSQL with both storage areas, independent MCP wire fixtures, controlled Entra/OAuth substitutes, captured outbound requests and browser flows. Include negative tests at every trust boundary. Exercise load balancing without affinity and deliberately inject failures. Scan all captured telemetry for seeded credentials.
- Validate a real test tenant and target clients separately from simulated flows. Record exact client versions, registration paths, negotiated protocols, successful and unsupported behaviors. Mock success alone cannot establish client compatibility. Milestones specify required evidence.
- From M11a, validate every example configuration file offline against its intended schema and check JSON fragments from operator guides in context. Verify editor completion and diagnostics, compare shared constraints and defaults with the loader and run `--validate` on example graphs with synthetic credentials.
- From M15, run browser journeys against controlled providers and smoke-test the packaged image. Inspect desktop and mobile renders for every screen and state. Confirm real Rive playback, accessibility, static and failure modes, same-origin resource loading, unaltered authorization outcomes and absence of sensitive data in asset traffic or diagnostics.
- From M16, follow the published setup with isolated examples. Cross-check settings, overrides, diagrams and guidance against final code, schema, deployment files and observed flows. Verify rendering, readable text alternatives, working links and safe examples. Distinguish manifest validation from live deployment evidence.

## Engineering conventions

Apply the shared `code-quality` skill during implementation and review. Use the exact name `MCPKoskino` for the system and root namespace. Name the solution `MCPKoskino.slnx`. Prefix project names, assembly names, project namespaces and test projects with `MCPKoskino.`. Use the same spelling in MCP server identity, UI, documentation and telemetry service names. Keep shared capabilities in libraries and executables in `.Host` projects. Keep credentials and live tenant fixtures out of source control.

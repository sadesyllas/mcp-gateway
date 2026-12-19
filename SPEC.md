# SPEC — MCPKoskino

> Current requirements and design decisions for MCPKoskino. Change agreed requirements here before affected implementation. Git records history. MILESTONES.md tracks progress only.

## Purpose and scope

MCPKoskino gives an MCP client one HTTPS endpoint per portal. The request subdomain selects the portal. A portal exposes a policy-controlled union of tools from its configured MCP servers. Users can connect any subset of OAuth backends, keep those connections across portal logouts and manage them on their next visit. Claude Code, Codex and independent agent frameworks should work through standard protocol features.

Build a modular .NET 11 monorepo rooted at `MCPKoskino`. Provide a small, accessible connection flow. Prioritize predictable authorization, credential isolation, operability and scale.

Release one covers tools over Streamable HTTP on both sides, including interoperability tests with older compatible MCP clients. Support delegated Entra users, agents acting for users and app-only workloads. A portal can serve one tenant or an explicit set of tenants. The first live backend is [Atlassian MCP](https://mcp.atlassian.com/v2/mcp). Its signed-in account may differ from the portal account.

**Agreed authentication architecture A.** MCPKoskino is an OAuth proxy for interactive clients. Entra authenticates the user. MCPKoskino runs the backend connection wizard and issues opaque reference access tokens. The same portal also accepts direct Entra access JWTs for delegated and app-only callers. Both paths use the same portal authorization rules.

## Structure and components

Start with one horizontally replicated ASP.NET Core deployment. The portal terminates MCP as a server and makes independent MCP client requests to backends. It must understand tool names, capabilities, credentials and errors on each side. A transparent HTTP reverse proxy cannot enforce that contract.

| Location under src/ | Responsibility |
| --- | --- |
| `Hosts/MCPKoskino.Portal.Host` | Composition, Kestrel, routes, authentication schemes, simple server-rendered pages, health and shutdown. Keep executable entry points under Hosts. |
| `Libraries/MCPKoskino.Core` | Portal, principal, backend, grant and tool identifiers, policy decisions and contracts. Independent of HTTP, SDK and Redis types. |
| `Libraries/MCPKoskino.Configuration` | Strict JSON contracts, defaults, validation, secret references and immutable portal lookup. |
| `Libraries/MCPKoskino.Identity` | Entra validation, portal authorization and browser-to-caller binding. |
| `Libraries/MCPKoskino.OAuth` | Client-facing authorization server, registration, PKCE, reference token validation, persistence and revocation. |
| `Libraries/MCPKoskino.Connections` | Sequential linking, consent, credential selection, expiry and refresh rules. |
| `Libraries/MCPKoskino.Redis` | Protected records, atomic transitions, one-use state and expiration. |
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
| Backend state | `StackExchange.Redis` 3.5.x with a shared multiplexer and atomic conditional updates. A generic distributed cache lacks the required refresh and logout coordination. Use a supported Redis 8.x service for integration tests. |
| Observability | `Serilog.AspNetCore` 11.x, `Serilog.Sinks.Console` 6.x, `Serilog.Sinks.OpenTelemetry` 4.x if exporting logs directly. OpenTelemetry.Extensions.Hosting, Instrumentation.AspNetCore, Instrumentation.Http and Exporter.OpenTelemetryProtocol 1.22.x. |
| Verification | `xunit.v3` 4.x, `Microsoft.AspNetCore.Mvc.Testing` 11.x, `Testcontainers.Redis` 4.17.x on Docker/Colima and Microsoft.Playwright 1.x for browser flows. Run real Kestrel for transport and replica tests. |

## System interactions

### Configuration and routing

- `defaults.json` supplies shared backend settings such as session cap, storage TTL, timeout and catalog limits. `backends/<id>.json` defines **one backend** with stable ID, public tool code, exact endpoint, auth configuration, tool rules and explicit overrides. `policies/<id>.json` defines a reusable Entra access policy. `portals/<id>.json` maps exact public hostnames to canonical origins, trusted API registrations, a policy ID and an ordered list of backend IDs. Multiple portals can reference one definition without sharing user grants.
- Inherit omitted scalar defaults. Replace lists as units, reject ambiguous nulls, never merge credentials across auth modes. Keep credentials out of tracked JSON. Fixed header values may be nonsecret literals or references to runtime secrets. Require references for secrets. Publish a schema, sanitized examples and a validation command using the same loader as startup.
- Reject unknown or duplicate fields, unresolved references, ambiguous host or tool codes, unsafe URLs or header combinations, impossible policy combinations and nonpositive durations. Validate the entire graph before readiness. Version the JSON files and restart the host to apply changes. Prevent mixed policy versions serving traffic during a security-sensitive cutover. Invalidate affected grants and cached state if the destination, OAuth identity or trust settings change.
- At startup and with `--validate`, resolve `ConfigDirectory` and `SecretDirectory` independently. Explicit command-line options take precedence over the same named environment variables, which override the respective defaults of `config` relative to the working directory and `/run/secrets`. Use the selected read-only roots for the entire graph and all referenced and shared OAuth credentials. Support arbitrary mount locations, including projected volumes. Missing required inputs fail validation and readiness without falling back to another profile. The application has no home-directory convention. Apply path, JSON and secret changes on restart.
- Derive public URLs only from configured origins. Trust forwarded host and scheme only from configured ingress proxies. Reject unknown hosts before discovery and authentication. Require HTTPS, validate Origin when present and reject invalid origins with 403. Restrict outbound destinations including metadata, token and redirect targets. Check resolved addresses at connection time, explicitly authorize private services, block metadata endpoints and do not follow arbitrary redirects. Never let a tool argument select a transport destination.

### Deployment

- Use the same image and JSON contracts locally and on OpenShift. A Docker Compose setup must start the host, Redis for backend grants, PostgreSQL for OpenIddict and local dependencies with mounted config and secret files, without an installed SDK, Kubernetes or cloud secret provider. Provide a controlled provider setup and a separate live profile with documented HTTPS, DNS and callback prerequisites. Keep live credentials outside the checkout.
- Provide a local-only Docker Compose setup on Colima for interactive portal `atlassian-mcp` at `https://atlassian-mcp.mcpkoskino.test/mcp`. Its Entra web callback is `https://atlassian-mcp.mcpkoskino.test/signin-entra/atlassian-mcp`. Resolve the hostname to loopback and serve HTTPS with a trusted development certificate for that name. Keep the stack private and preserve host, Origin and forwarding checks. Document repeatable setup, validation and teardown, including how to undo only the local resolution and trust changes made for this setup. Use synthetic examples and keep tenant-specific configuration, secrets and private keys outside the checkout. The empty catalog must be testable locally without a live tenant or Atlassian connection.
- Target OpenShift with an [arbitrary-UID compatible image](https://docs.redhat.com/en/documentation/openshift_container_platform/4.18/html/images/creating-images), unprivileged ports, TLS Route, Service, Deployment, probes, resource settings and graceful shutdown. Mount versioned JSON from ConfigMaps and credential files from Secrets synchronized by [External Secrets Operator](https://external-secrets.io/latest/api/externalsecret/). Show how a Vault-backed `ExternalSecret` populates a Secret, how its keys map to mounted files and how the two path settings select the mounts independently of any home directory. Document key-ring persistence across replicas, rotations and rollout. No platform-specific secret API in application libraries. Test the same logical configuration under both deployment profiles.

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
- Provide commands to save the Entra proxy and test workload secrets privately without echoing them or placing real values in command arguments, history, environment variables, logs or the checkout. Mount only each service's required files read-only. Only the client uses the workload secret. Keep `client-secrets/` outside every portal mount.
- Allow environment overrides for local paths in the scripts and Compose. Document precedence and distinguish host source paths from container mount locations. Keep the synthetic provider, its credentials and tests isolated from the normal project and its files. Preserve the existing development TLS reuse, trust and teardown behavior.

### Catalog and invocation

- Route `https://<portal>/mcp` to an independently authorized, stateless HTTP entry point. Target [MCP 2026-07-28](https://modelcontextprotocol.io/docs/2026-07-28/learn/versioning) including `server/discover` and per-request metadata. Test the 2025-11-25 handshake on the same endpoint. Negotiate each backend independently. Honor [Streamable HTTP](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http) media types, request headers, cancellation and errors. Advertise only supported capabilities. No reliance on sticky sessions, server push or a client always calling discovery first.
- Resolve portal, authenticate, authorize, then select eligible backends **on every list and call**. Fetch backend pages concurrently within bounded limits. Only include tools returned for the caller's effective credentials. Apply exact case-sensitive allow and deny rules to original names. Deny unlisted tools unless the operator explicitly allows all. Deny wins. A new upstream tool must never bypass a restrictive allowlist.
- Publish `<code>__<originalName>` with a unique, stable code that excludes the delimiter, for example `git__search`. Preserve valid tool schemas, descriptions, annotations and structured results. Treat upstream metadata as untrusted. Enforce [MCP tool constraints](https://modelcontextprotocol.io/specification/2026-07-28/server/tools), including header annotations. Exclude ambiguous, invalid or oversized names with safe diagnostics. Never truncate two tools to the same name.
- Order by public name. Bound total fetch time, pages, bytes and tool count. Detect cursor loops. Use opaque tamper-protected, short-lived cursors bound to portal, caller, client, policy and effective catalog. Reject stale or foreign cursors and require a fresh list. Never put credential values in a cursor or shared catalog. A fresh list reflects changed eligibility even without change notifications.
- Resolve an exact allowed mapping before dispatch, including on a direct call with no preceding list. Do not trust a prefix alone. Recheck backend access, restore the original tool name and reconstruct the outbound MCP headers from the validated request. Forward only to that backend. Propagate deadlines and cancellation. Do not replay a possibly executed tool, including after a timeout, refresh or backend 401.
- Connected backends can contribute zero tools. A skipped backend contributes none. An unavailable backend should not block healthy ones. Distinguish an empty authorized catalog from an outage. Return healthy results and surface degradation on the connections page and in telemetry. If every eligible discovery fails operationally, return a retryable failure. Never label an outage as a logout.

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

### First live backend

Use `https://mcp.atlassian.com/v2/mcp` with interactive OAuth and a small read-only tool selection for acceptance. Follow the [resource-specific metadata](https://mcp.atlassian.com/.well-known/oauth-protected-resource/v2/mcp) and validate the advertised issuer. The origin-level legacy authorization metadata is for a different endpoint. Verify S256, the registration method supported by the deployment, requested scopes, refresh when granted and [Atlassian site and redirect restrictions](https://support.atlassian.com/atlassian-ai-gateway/docs/configure-oauth-2-1/). Do not assume a publicly reachable client metadata document exists for local Docker. Use dynamic client registration locally when the backend advertises it. Support pre-registration or client metadata where available. Protect and reuse any resulting registration credentials across replicas.

Require the returning browser to match the initiating portal principal. Bind the independent backend grant to that principal through the authorization transaction. Do not compare Entra and backend emails, usernames, tenants or subject identifiers. Show the selected provider account and site when reliably available. Replacing it must invalidate prior client approvals for the replaced binding.

### Redis records and lifetime

- Identify one current OAuth grant by stable identity, portal ID and backend ID. Use the validated issuer environment, principal kind, tenant ID and object ID. Use opaque storage keys. Record backend configuration binding, generation, granted scopes, protected access and optional refresh tokens, token expiry, original authorization time and absolute deadline. Separate short-lived browser transactions, client permission and refresh coordination from the grant. Never store incoming Entra bearer tokens as backend credentials.
- Configure `maxSessionTime` per backend with a **24-hour** default. Set the immutable deadline from initial successful authorization. `storageTtl` defaults to that cap. At each successful credential write set Redis expiry to the earliest of write time plus storage TTL, absolute deadline, known grant expiry and access-token expiry if refresh is impossible. A shorter TTL resets only on successful credential writes, never on reads. It may force an earlier reconnect and cannot extend the absolute deadline.
- Recheck absolute expiry and provider expiry on every use. Refresh on demand shortly before access expiry or when expired and a refresh token remains usable. A locally unexpired record is evidence of a connection, not proof against remote revocation. Use provider expiry and supported introspection or authorized discovery to check usability. Never assume an opaque token is a JWT. Define a safe provider-specific lifetime or validation method for tokens without expiry. Display unavailable verification separately.
- Coordinate refresh per grant across replicas using an atomic, expiring ownership claim and conditional versioned writes. Waiters re-read the winner. Protect rotating refresh tokens, replace on rotation and retain the prior one only when permitted. A stale response must fail if ownership changed, the key expired, logout occurred or a newer login won. Do not blindly retry a refresh with uncertain outcome. Treat ambiguous rotation as requiring recovery if safe reuse cannot be established.
- On `invalid_grant`, definitive revocation, expired nonrefreshable access or hard deadline, invalidate the affected generation, stop refresh and require reconnection. Reject late commits and never resurrect expired data. A transient provider failure preserves recoverable state and reports temporary unavailability. Backend 403 alone does not prove token expiry. Redis errors fail closed for dependent operations, with no fallback to another credential. No backend requests after known expiry. Calls already dispatched may finish.
- Protect secrets in transit and at rest. Use restricted Redis ACLs and TLS, application-level [Data Protection](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-11.0) with purpose and ownership binding, a protected key ring shared across replicas and stored separately from Redis and documented rotation. Do not restore stale grants or consent on failover. Define a recovery procedure that invalidates potentially stale state before serving again if acknowledged changes may have been lost. [Redis replication](https://redis.io/docs/latest/operate/oss_and_stack/management/replication/) alone cannot guarantee durable logout.

## Telemetry

Use Serilog for structured logs and OpenTelemetry for distributed traces and metrics. Export all three signals to an OpenTelemetry Collector over OTLP. Use a single log export path and structured console output for local development. Correlate with trace and span IDs. Export asynchronously with bounded queues and measure drops. Telemetry outages must not block authentication or tool calls.

- Record portal decisions, backend selection, link, skip, disconnect, policy denials, refresh outcomes, timeout and error categories. Trace HTTP, discovery, policy, Redis, OAuth, list fan-out and call duration. Emit request and dependency latency distributions, throughput, active calls, rate limits, catalog failures, refresh contention, expired sessions and reconnect counts.
- Allowlist fields and low-cardinality dimensions such as configured portal and backend IDs, operation and outcome. No user IDs, raw hosts, arbitrary tool arguments or URLs as metric labels. Never export credentials, reference tokens, cookies, JWT claims, authorization codes, state, PKCE material, Redis values, request or response bodies, tool arguments or results. Suppress query strings, untrusted baggage, sensitive route values, raw exception data and unsafe SDK diagnostics. Apply before export and cover ingress access logs and failure paths in deployment guidance.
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
- For delegated users require a user identity and API scope. For workloads require positive app-only identification (`idtyp=app` configured on the API registration), verified service principal and application permission in `roles`. Do not infer app-only identity merely from missing scopes. Support existing Entra client-credentials tokens without a browser. Allow app-only callers to use only explicitly permitted fixed or mapped credentials. MCPKoskino must never acquire backend tokens on their behalf or reuse an interactive Redis grant for them.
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

- Share client registrations, authorizations, codes and protected reference token records across replicas. Use OpenIddict with PostgreSQL through EF Core and Npgsql. Protect persisted payloads and share protected signing and encryption credentials across replicas. Keep the backend grant store in Redis separate from the authorization server lifecycle. Document schema migrations, retention, key rotation and recovery without restoring revoked sessions.
- Enable both [token entry checks](https://documentation.openiddict.com/configuration/token-storage.html) and [authorization entry checks](https://documentation.openiddict.com/configuration/authorization-storage.html) per request. A committed session revocation must reject the next request on every replica. No stale positive cache or lagging replica may override it. Reject unauthorized revocation attempts. If the authoritative store is unavailable, fail dependent operations closed with a temporary service error. Do not redirect callers into a login loop.
- Portal session logout revokes the associated MCPKoskino authorization and tokens and clears its browser state. Direct Entra JWTs follow their own lifetime. Retaining an independent Redis grant after logout must never authorize a disconnected or unapproved client.

### User journey and client consent

1. Run the wizard inside the interactive authorization transaction before issuing the client code. For direct delegated callers provide a stable `/connections` page linked in server instructions and client setup guidance, with [URL elicitation](https://modelcontextprotocol.io/specification/2026-07-28/client/elicitation) when supported and appropriate. Include guidance even for an empty list. App-only callers bypass the wizard.
2. For a separate connections visit, authenticate the browser through Entra OIDC. Bind the interaction to the same tenant, user, portal and verified calling application through a short-lived opaque, one-use transaction initiated from an authenticated request. Recheck API permissions with a portal-scoped access token for the browser flow. For direct clients without URL elicitation, record a bounded pending request on authenticated discovery or listing. After sign-in at the stable page, show only that user's pending clients for this portal. Require explicit selection and confirmation. A manual visit without a linked request can manage existing connections but cannot grant an arbitrary client access. Do not use a client-supplied display name as identity.
3. Display eligible OAuth backends in configuration order. Show connected, needs sign-in, disconnected and temporarily unverifiable states. Offer keep, skip, disconnect or reconnect as applicable. Ask one at a time and allow finishing with none. Explain the effect of replacing a shared grant on other clients. Obtain [per-client consent](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/security-considerations) before third-party redirects and before another client can use a retained grant. Store consent separately for the principal, portal, verified client, backend and authorized scope/account binding. Re-evaluate on replacement, expanded access or revocation.
4. MCPKoskino acts as the backend OAuth client. Allow a configured registration method per provider. Validate server and issuer metadata against the configured trust boundary. Use authorization code with verified PKCE S256, the backend resource indicator on authorization and token requests, minimal scopes, exact redirects and issuer checks. Bind single-use state to initiating browser, principal, portal, client, backend, issuer and current operation. Enforce expiry, CSRF defenses, secure host-only cookies, OIDC nonce, no-store and no-referrer. An aborted or failed connection must not corrupt other grants or authorize the next server silently.
5. On completion, show a summary and guide the user to relist tools or reconnect the client. A stale call to a known permitted tool with lost authorization returns an actionable, sanitized reconnect result or supported URL flow. A denied or unknown tool returns a protocol error without leaking hidden names. Keep backend failures distinct from a portal 401. Never require secrets in chat or tool arguments.
6. On portal sign-out cancel pending actions, apply the session revocation rules above and preserve valid backend grants for the next visit. Disconnecting a backend removes that user's shared grant for that portal and backend across all clients, including local access and refresh tokens and associated client permissions. Prevent stale callbacks from recreating the grant and attempt provider revocation when supported. Distinguish local disconnect from global provider sign-out.

## Performance

Plan for parallel replicas behind an HTTPS load balancer with no required affinity. Reuse transports without sharing mutable auth state. Bound work per request, caller, portal and backend. Limit concurrency and fan-out, use end-to-end budgets, return 429 with retry guidance on admission limits, drain on shutdown and isolate slow backends. Specify which limits are replica-local versus fleet-wide. Avoid adding a shared tool cache before measuring the cost of discovery and proving isolation.

Measure a baseline with two replicas, Redis, PostgreSQL and controlled backends. Run separate cold list, warm list, direct call, mixed identity and simultaneous expiry workloads. Report throughput, p50/p95/p99 latency, proxy overhead versus direct backend, errors, timeouts, memory, CPU, saturation and recovery under failure. Record hardware, payloads, fan-out and concurrency. No numeric performance threshold applies.

## Verification

- Use `dotnet restore`, `dotnet build --configuration Release --no-restore`, `dotnet test --configuration Release --no-build` and `dotnet format --verify-no-changes --no-restore` against the root solution. Check dependency compatibility and advisories. Keep local verification reproducible on Docker through Colima.
- Combine deterministic clock and policy tests, real Redis, independent MCP wire fixtures, controlled Entra/OAuth substitutes, captured outbound requests and browser flows. Include negative tests at every trust boundary. Exercise load balancing without affinity and deliberately inject failures. Scan all captured telemetry for seeded credentials.
- Validate a real test tenant and target clients separately from simulated flows. Record exact client versions, registration paths, negotiated protocols, successful and unsupported behaviors. Mock success alone cannot establish client compatibility. Milestones specify required evidence.

## Engineering conventions

Apply the shared `code-quality` skill during implementation and review. Use the exact name `MCPKoskino` for the system and root namespace. Name the solution `MCPKoskino.slnx`. Prefix project names, assembly names, project namespaces and test projects with `MCPKoskino.`. Use the same spelling in MCP server identity, UI, documentation and telemetry service names. Keep shared capabilities in libraries and executables in `.Host` projects. Keep credentials and live tenant fixtures out of source control.

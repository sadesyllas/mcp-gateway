# MILESTONES — MCPGateway

> Derived from [SPEC.md](SPEC.md). Work proceeds in order. Each milestone must be Done and Tested before the next begins. Under `spec-iterate`, each milestone must also pass independent review before advancing.

## Current work

- **Milestone:** M15e — Version 1 configuration core
- **Next action:** `spec-exec` to remove only [M15e’s conversion work](#m15e--version-1-configuration-core), verify affected paths and hand off to independent `spec-review` for confirmation and disposition of [R90](REVIEW.md#m15e--version-1-configuration-core) as outside v1 scope. Pause before M15f.
- **Blocker:** None. [D109](DECISIONS.md) supersedes D108.
- **Verification:** Linux Release passed 667/667 at `772098f` (recorded in `57221a0`). Targeted verification of the removal is pending.

## Tracking

| # | Milestone | Done | Tested | Reviewed |
|---|---|:---:|:---:|:---:|
| M0 | Solution and host | ✅ | ✅ | ✅ |
| M1 | Configuration and trusted routing | ✅ | ✅ | ✅ |
| M2 | Direct Entra authentication and policy | ✅ | ✅ | ✅ |
| M3 | OAuth proxy and reference tokens | ✅ | ✅ | ✅ |
| M3a | Entra Application ID URI and local HTTPS | ✅ | ✅ | ✅ |
| M3b | Private local environment and configurable mounts | ✅ | ✅ | ✅ |
| M4 | Revocation and client compatibility | ✅ | ✅ | ✅ |
| M5 | Telemetry and credential protection | ✅ | ✅ | ✅ |
| M6 | Single backend and explicit headers | ✅ | ✅ | ✅ |
| M7 | Aggregation and tool policy | ✅ | ✅ | ✅ |
| M8 | PostgreSQL grants and deadlines | ✅ | ✅ | ✅ |
| M8a | MCP tool call continuations | ✅ | ✅ | ✅ |
| M9 | One interactive backend | ✅ | ✅ | ✅ |
| M10 | Refresh and recovery | ✅ | ✅ | ✅ |
| M11 | Sequential connections and logout | ✅ | ✅ | ✅ |
| M11a | JSON Schemas and configuration examples | ✅ | ✅ | ✅ |
| M11b | Portal mappings and tool policy | ✅ | ✅ | ✅ |
| M11c | Common Entra return and browser handoff | ✅ | ✅ | ✅ |
| M11d | Shared backend returns and registration binding | ✅ | ✅ | ✅ |
| M11d1 | Rename the application to MCPGateway | ✅ | ✅ | ✅ |
| M11e | Named connections and portal permissions | ✅ | ✅ | ✅ |
| M11f | Browser transaction isolation | ✅ | ✅ | ✅ |
| M11g | Database cleanup after redeployment and expiry | ✅ | ✅ | ✅ |
| M12 | Replica resilience and capacity | ✅ | ✅ | ✅ |
| M13 | Docker and OpenShift delivery | ✅ | ✅ | ✅ |
| M14 | Client and operator acceptance | ✅ | ✅ | ✅ |
| M15 | Animated portal controls and interaction feedback | ✅ | ✅ | ✅ |
| M15a | Cloudflare portal and MCPGateway local names | ✅ | ✅ | ✅ |
| M15b | User-managed named connections | ✅ | ✅ | ✅ |
| M15b.1 | Connection management UX simplification | ✅ | ✅ | ✅ |
| M15c | Direct application names, access review and safe redeployment | ✅ | ✅ | ✅ |
| M15d | Optional HTTP hooks for tool calls | ✅ | ✅ | ✅ |
| M15e | Version 1 configuration core | ⬜ | ⬜ | ⬜ |
| M15f | Automatic MCP client registration | ⬜ | ⬜ | ⬜ |
| M15g | OAuth client credentials for backends | ⬜ | ⬜ | ⬜ |
| M15h | Reusable hooks and upstream authentication combinations | ⬜ | ⬜ | ⬜ |
| M15i | Offline authoring tools and validated configuration recipes | ⬜ | ⬜ | ⬜ |
| M16 | Illustrated README, operator runbook and source documentation | ⬜ | ⬜ | ⬜ |

- **Done** means the implementer has implemented the acceptance criteria.
- **Tested** means the implementer has passed the required verification.
- **Reviewed** means the reviewer has passed the changes through `spec-review`.

✅ indicates achieved and ⬜ indicates pending. Reviewed may lag when the user requests continued implementation. A review pass freezes that milestone's definition and tracking row. Plan subsequent changes in a new milestone. Check Current work against the spec and Git on resumption.

Each milestone runs the applicable [solution checks](SPEC.md#verification) and the additional tests below. Extend telemetry and negative credential checks as each capability lands. Never mark blocked live checks as passed.

From M11f through M13, implementers and independent reviewers defer only cases that launch a browser, including headless Playwright runs, to [M14](#m14--client-and-operator-acceptance). Record the exact exclusions as deferred. Run all remaining checks, including simulated browser flows and deterministic tests in mixed classes such as `OAuthTests`. Filtering by class or the word “Browser” would omit required tests. Resume unfiltered runs in M14 and retain them through final combined verification.

## M0 — Solution and host

**Scope.** Establish the stable .NET 11 toolchain, solution, central dependencies, root namespace, minimal host, first library and test projects. Disable unsafe default logging before any authenticated traffic.

**Acceptance criteria.** A clean checkout builds `MCPKoskino.slnx` with a supported stable SDK. The product name and root namespace are exactly `MCPKoskino`. The host starts, exposes bounded health responses and stops cleanly. The library has no host dependency. A Docker-only checkout can build and start the host and local dependencies, including Redis and PostgreSQL, with Compose.

**Required tests.** Verify SDK selection, restore, Release build, tests, formatting, dependency checks and host startup/shutdown. Check project, assembly and namespace prefixes including tests and the MCPKoskino.Portal.Host entry point. Prove a disposable Redis can run via Testcontainers on Colima. Smoke-test Compose startup without a host SDK and verify the image can run as an arbitrary unprivileged UID.

## M1 — Configuration and trusted routing

**Scope.** Implement versioned JSON contracts, schema and examples, override semantics, validation, canonical origin and ingress trust rules.

**Acceptance criteria.** Two subdomains select distinct portals sharing a backend and a named policy. Examples cover single and multiple tenants, delegated and app-only alternatives and mounted secrets. JSON changes take effect after restart. Invalid graphs fail validation and readiness with a safe field location. Unknown hosts and forged forwarding cannot select a portal or influence generated URLs.

**Required tests.** Exercise inheritance, empty lists, malformed JSON, duplicate IDs and names, dangling policy references, missing secrets, illegal endpoints and header maps. Test TLS termination, spoofed hosts, forwarded headers and invalid Origin on real HTTP requests.

## M2 — Direct Entra authentication and policy

**Scope.** Establish an empty protected MCP endpoint, direct Entra JWT validation, reusable policies and a common caller model. Keep the Entra app ID and OAuth client identity distinct.

**Acceptance criteria.** A known portal challenges missing or invalid bearer credentials. Delegated users and service principals can reach the empty tool list under separate rules. Every condition within a matching alternative must pass. If Entra omits groups, group-dependent alternatives fail. App-only callers cannot inherit interactive grants or enter the wizard. Policy denials return 403.

**Required tests.** Verify signatures, expiry, issuer and tenant pairing, key rotation, audience, scopes, roles, group membership and overage, actor type, service principal restrictions and attempted mixing of policy alternatives. Reject ID tokens and browser cookies as MCP credentials.

## M3 — OAuth proxy and reference tokens

**Scope.** Add shared OpenIddict storage in PostgreSQL through EF Core and Npgsql, client pre-registration and validated Client ID Metadata Documents, protected resource and issuer discovery, Entra sign-in and the authorization code exchange. Start with a wizard containing zero backends.

**Acceptance criteria.** Interactive discovery points to MCPKoskino. The browser completes Entra authorization and finishes the wizard before the client receives a one-use code. Redemption returns an opaque reference access token. The same endpoint accepts direct Entra access JWTs under the same policy. The MCP client never receives Entra or backend credentials. Diagnostics contain no credentials.

**Required tests.** Check both RFC 9728 paths, RFC 8414 metadata, both registration methods, registered redirects, resource binding, separate state and S256 exchanges, callback issuer, cancellation and expired transactions. Reject code replay, wrong verifier, changed client or resource, invalid references, credential type confusion and fallback after failed validation. Verify protected persistence across restart, schema setup and a callback completed on another replica.

## M3a — Entra Application ID URI and local HTTPS

**Scope.** Make the [Entra Application ID URI](SPEC.md#interactive-authorization-and-reference-tokens) configurable per interactive portal. Update the schema, validation, examples and guidance for proxy and direct clients. Provide a repeatable [local HTTPS setup](SPEC.md#deployment) with Docker Compose on Colima. Use controlled fixtures for this milestone. Live tenant and client acceptance stays in M4.

**Acceptance criteria.** The proxy requests `api://<API-app-guid>/mcp.access` for the local API and retains the canonical MCP resource prefix when the setting is omitted. JWT audience checks still require trusted API GUIDs. Discovery, MCP authorization and redemption use `https://atlassian-mcp.mcpkoskino.test/mcp` for portal `atlassian-mcp`. The Entra web callback is `https://atlassian-mcp.mcpkoskino.test/signin-entra/atlassian-mcp`. The documented setup provides loopback resolution, trusted development TLS and an empty catalog without public exposure. Keep tenant data, private keys and secrets outside the checkout. Setup and teardown preserve unrelated host entries, trust settings and services.

**Required tests.**

- Exercise validation and startup with an omitted, valid and malformed identifier. Capture the delegated scopes and callback for sign-in and `/connections` with a controlled provider. Complete the flow and reject an incorrect audience, insufficient permission and substitution of the Entra identifier for the MCP resource.
- Start the local stack on Colima with synthetic settings and mounted secrets. Validate the graph and make real HTTPS requests to the named host with certificate chain and hostname verification enabled. Check readiness, the MCP 401 challenge, both protected resource metadata paths, issuer discovery and the initial authorization redirect. Verify host, Origin and forwarding protections and loopback-only exposure.
- Repeat setup and teardown, checking for unintended changes and leaked fixture credentials in logs or tracked files. Confirm the original Compose smoke test still passes.

## M3b — Private local environment and configurable mounts

**Scope.** Migrate the existing [private local environment](SPEC.md#private-local-environment), update scripts, Compose and operator and client guidance, and verify [path selection](SPEC.md#configuration-and-routing) in the normal image. Include a worked OpenShift mount example. Use synthetic credentials for testing. Live Entra checks stay in M4. Full OpenShift delivery stays in M13. No live Vault or cluster access is required.

**Acceptance criteria.**

- The private deployment uses `~/.mcpkoskino/environments/local/` by default. The actual upgrade preserves the existing graph and any secrets, updating only the required proxy filename and references. Reruns and conflicts leave existing data recoverable. Additional portals and backends need no change of environment root. Empty backend lists and directories remain valid.
- Document and provide commands to prepare the local database and OAuth files, save the two Entra secrets privately, validate, start, stop and recover the deployment. Never seed the private profile with synthetic Entra credentials. The normal image works without the workload secret and cannot access it. Controlled tests and teardown cannot modify the private deployment.
- Explain and honor host-side path overrides in scripts and Compose. Startup and `--validate` use the same path precedence and read-only files, including on non-home mounts. Show a ConfigMap and Vault-backed `ExternalSecret` to Secret mapping with matching filenames, volume mounts, environment settings and restart instructions. Keep real secret values out of the environment, output and repository.

**Required tests.**

- Exercise a disposable migration with multiple portals, shared policies, populated and empty backend assignments, present and absent credentials, reruns, conflicts and recovery. Check permissions and both secret-saving commands with distinct markers. Verify the actual local migration separately by comparing configuration and file presence privately, reporting only the outcome. Leave any missing Entra credentials for the user to supply.
- Test defaults, independent environment overrides and explicit command-line precedence for startup and `--validate`. Use arbitrary read-only paths outside home, including projected volume symlinks for JSON, referenced secrets and OAuth files. Verify missing required inputs fail validation and readiness safely, and changes apply on restart. Check the documented mount example against the tested layout.
- On Colima run the existing Compose and controlled HTTPS smoke suites and exercise the normal image with an isolated synthetic deployment and overridden paths. Check validation, readiness, trusted HTTPS, project separation and teardown. Inspect effective mounts and environment for service isolation, including exclusion of client credentials. Scan command output, logs and tracked files for seeded values.

## M4 — Revocation and client compatibility

**Scope.** Verify token and authorization status on every request. Prove the agreed expiry, renewal and revocation behavior across replicas and test real client login before adding backend complexity.

**Acceptance criteria.** The next request after committed token or session revocation fails on both replicas. A store outage prevents reference-based access without weakening direct JWT validation. Policy changes take effect on both paths. Reference access ends by Entra token expiry. Renewal requires fresh Entra authorization with SSO when available. Clients can finish login with zero tools and manage connections.

**Required tests.** Revoke individual token and parent authorization separately, race logout with requests, test expired Entra authority, renewal, store loss, cross-portal replay and client timeout during the wizard. Exercise Claude Code, Codex and an independent MCP client against a test tenant. Verify current and older handshake-based clients, headless client credentials, both bearer types and the direct empty-catalog handoff without URL elicitation. Check the MCP server identity is `MCPKoskino`.

## M5 — Telemetry and credential protection

**Scope.** Establish shared instrumentation, correlated logs, metrics, tracing, OTLP export, audit events and safe diagnostics.

**Acceptance criteria.** Operators can distinguish routing, authentication, authorization and dependency failures. No credential appears in telemetry. Export problems have bounded impact.

**Required tests.** Capture console and collector output for successes and failures. Seed headers, queries, claims, payloads, exception messages and baggage with unique markers. Assert absence across all signals, bounded labels, working correlation and continued service with an unavailable collector.

## M6 — Single backend and explicit headers

**Scope.** Discover and call one controlled MCP server using fixed and mapped credentials. Enforce a restrictive tool policy from the first outbound request.

**Acceptance criteria.** Only eligible operations reach the configured target. The target receives exactly the expected credentials and original tool name. Missing required values exclude its tools. Custom headers support opaque values, fixed headers, rename and Bearer prefix. The operator sees a warning for the nonstandard relay mode. Requests never inherit another caller's credentials. App-only callers use authorized fixed or mapped credentials only. MCPKoskino acquires no backend tokens for them.

**Required tests.** Inspect recorded wire traffic for mixed callers, missing and duplicate headers, malicious values, conflicting targets, redirects, disallowed addresses, backend refusals, malformed schemas, structured results, cancellation and timeout after dispatch. Exercise a separate synthetic OAuth credential in a custom header with each portal bearer type, an absent optional field and a second backend. Assert no relay to the wrong service, no forwarded portal bearer, no storage or refresh of mapped secrets, no leaked values in diagnostics and no call replay.

## M7 — Aggregation and tool policy

**Scope.** Compose a deterministic paged catalog and route calls across multiple backends. Isolate partial failures and cap work.

**Acceptance criteria.** Identically named tools have distinct stable names. Listing and direct calling enforce identical policy. Deny unlisted tools unless the operator explicitly allows all. Explicit denies take precedence. Skipped, denied and failed backends cannot be reached by guessing names. Healthy results survive one backend failure.

**Required tests.** Vary portal, principal, credentials, policy and order. Exercise cross-version calls, name boundaries, duplicate tools, deny precedence, stale and foreign cursors, page loops, empty lists, all-failed outage, slow discovery and header reconstruction. Verify unauthorized calls produce no downstream tool execution.

On portal A, configure one controlled MCP endpoint as backend IDs `alpha` and `beta` with codes `a` and `b`, distinct synthetic credentials and different tool filters. Assign only `alpha` to portal B. Allow `search` on both IDs and `read` only on `beta`. Verify A lists `a__search`, `b__search` and `b__read`, while B lists only `a__search`. Capture discovery and direct calls to verify each ID uses its own credentials and calls use the original tool names. Reject `a__read` on both portals and all `b` calls on B without executing a tool.

## M8 — PostgreSQL grants and deadlines

**Scope.** Replace Redis storage behind `IGrantStore` with [PostgreSQL grants](SPEC.md#postgresql-grants-and-lifetime) using the existing EF Core/Npgsql stack. Include `backend_auth` migrations, protected records, atomic transitions, refresh lease primitives, cleanup, diagnostics and recovery guidance. Retire the earlier Redis setup requirement in M0. Remove Redis projects, packages, runtime and secret wiring, Compose services and dependencies, examples, setup instructions, fixtures, test images and smoke-test assumptions in this milestone.

**Acceptance criteria.**

- The shared database serves both lifecycles. Backend state uses its own schema, the existing database mount and protected key ring. Migration preserves OpenIddict sessions and keys. No additional storage service or secret is required. Configuration validation and readiness reflect actual dependencies.
- Each authorized principal, portal and backend has at most one current grant. Only explicitly approved clients can use its credentials. Bind permissions to generation, account and scopes. Consume each browser-bound transaction once, within ten minutes and before caller authority expires. Commit only while live and current. Replacement, disconnect and revocation invalidate affected permissions and fence late callbacks, refreshes and stale writes.
- Enforce the default 24-hour absolute cap, overrides, provider deadlines and any shorter `storageTtl` at access and conditional writes across replicas and restarts. Only successful credential writes reset the storage interval. Index expiry and delete expired state in bounded `BackgroundService` batches. Delayed cleanup never extends authority. Versioned mutations and expiring fenced leases protect concurrent work. M10 integrates provider refresh.

**Required tests.**

- Use a deterministic clock and real PostgreSQL. Apply migrations to empty and existing OAuth databases and restart across replicas. Exercise concurrent state consumption, approval, replacement, lease expiry and takeover, cancellation of a first login, stale commits after deletion or reinsertion, and expiry boundaries with cleanup stopped. Race multiple cleanup workers against renewal. Check indexes, batch bounds, cancellation and backlog telemetry.
- Exercise tenant, policy, account, client and configuration isolation, denied workloads, record swapping, corrupt payloads, key rotation, unavailable storage and rollback to a stale backup in isolation. Verify invalidation before reopening, including revoked sessions, consumed transactions and disconnected grants. Inspect rows and captured telemetry for seeded secrets.
- Run Colima Compose and controlled HTTPS and deployment smoke suites, including existing private mount conventions with synthetic files. Check the dependency graph, images, setup, examples and tests for complete removal of Redis dependencies. Verify empty and direct-only profiles still work.

Use M7's shared endpoint with synthetic OAuth grants for the same principal on A/`alpha`, A/`beta` and B/`alpha`, plus a second principal on A/`alpha`. Give the two backend IDs different session caps. Verify each lookup returns only the matching credentials and client permissions. Expire or replace one grant and check that the other grants, permissions and deadlines remain unchanged.

## M8a — MCP tool call continuations

**Scope.** After M8, extend the reviewed M6 dispatch path and M7 policy checks for [MCP multi round-trip tool calls](SPEC.md#tool-call-continuations). Update the schema, defaults, loader, examples, guidance and telemetry. Use controlled clients and backends. M9 adds managed OAuth credentials.

**Acceptance criteria.**

- Continue a `tools/call` only if the negotiated protocol supports it and the matching success response contains a valid `input_required` result. Handle state alone, supported inputs with state and supported inputs without state. Return final structured results. Preserve ordinary single-round and older-client calls. Advertise only capabilities safely supported end to end.
- Recheck authorization and bindings each round. Preserve the target, original name, arguments, required metadata and validated headers with a fresh JSON-RPC ID. Echo only the latest opaque state exactly when present. Supply matching responses to every requested input before dispatch. Protect caller resumption against tampering, replay and cross-call use across replicas.
- With no extra configuration, allow up to four additional rounds and sixteen requested inputs total per logical call ([D025](DECISIONS.md), pending user review). Inherit shared defaults and support independent bounded overrides per backend. Carry forward elapsed time, bytes and counts. Stop safely on failure or exhaustion. No SDK or transport retry may repeat a dispatch.

**Required tests.**

- Capture independent wire exchanges for all three forms, including actual supported inputs, multiple keys, changing and omitted state, consecutive rounds and completion. Assert exact POST counts, ID changes, metadata, capability filtering, response keys, arguments, headers and final result. Cover both portal bearer types, fixed and mapped credentials, modern and older peers, and a client without interactive capabilities.
- Reject wrong IDs, malformed or missing fields, duplicate keys, unsupported inputs even in otherwise valid maps, invalid responses, unsolicited state and continuation attempts on discovery, listing or incompatible protocols. Race parallel calls and replica resumption. Reject replay, expired or modified state and changes to caller, client, portal, policy, backend ID at a shared endpoint, credentials, tool or arguments.
- Test omitted settings, shared defaults, backend overrides, invalid limits, exact boundaries and cumulative exhaustion across rounds and replicas. Inject timeout, dropped connections, partial streams, ambiguous completion, cancellation, 401/403 and protocol errors at initial and later dispatch. Assert no extra tool execution, safe errors and no seeded state, input or credential data in logs, metrics or traces.

## M9 — One interactive backend

**Scope.** Connect the browser to the authenticated caller, obtain consent, complete one backend authorization and use M8’s PostgreSQL grant for discovery, execution and M8a continuations. Add a sanitized [Cloudflare profile](SPEC.md#live-backend-acceptance) and a supervised check with setup and teardown instructions. Update README and client guidance. Keep the Atlassian integration, example, tests and [verification history](docs/atlassian.md). Its live trial is optional.

**Acceptance criteria.**

- The same authorized user can complete the flow on another replica. Consume backend authorization state once before provider exchange and commit conditionally afterward, without holding database locks during the exchange. Only an approved client can use the current grant on each round. Skipping and cancellation leave no new credential. Managed backend tokens remain server-side.
- Use backend ID `cloudflare` on the existing `atlassian-mcp` development portal without renaming it or changing its Entra registration. The user connects their personal Cloudflare account independently of Entra. No match of email or subject is required. Apply the minimum OAuth permissions and exact tool policy in the spec. Record only sanitized evidence.

**Required tests.**

- Use browser automation, a controlled OAuth provider and an MCP backend. Verify exact redirects, S256, issuer, resource and scopes, browser binding, CSRF, expired and replayed state, mismatched initiating portal tenant or user, independent backend account, denied consent, client switching, token injection and sanitized callbacks. Race callback completion with replacement and disconnect. Check grant expiry, withdrawn consent and login expiry between rounds, including a replica switch.
- Model the Cloudflare metadata and minimum consent. Test the two baseline read scopes alone and with explicitly configured `offline_access` advertised only by the issuer. Reject that additional scope if the issuer does not advertise it. Reject unauthorized expansion. Check that only `whoami`, `search` and `docs` can appear and that direct calls to `execute` and all unlisted tools fail without dispatch. Seed personal data in provider and tool responses and verify its absence from logs, telemetry and check output.
- Through the existing HTTPS portal, verify real Cloudflare resource and issuer discovery, public registration, the exact `/signin-backend/cloudflare` callback, interactive consent and grant. List the filtered tools and successfully invoke a permitted read-only tool. Confirm the account privately. Record client version, protocol, registration method and outcomes without personal details or results. A registration alone cannot pass this check.

## M10 — Refresh and recovery

**Scope.** Use M8’s PostgreSQL leases and version checks for demand-driven refresh, token rotation, terminal failures, absolute expiry and actionable reconnect results.

**Acceptance criteria.** Concurrent consumers re-read the winning refresh. Hold no transaction or database lock during provider calls. Commit only with the live lease, fencing token, grant generation and version. Discard stale successes and failures. Require recovery when rotation is uncertain and safe reuse cannot be established. Healthy grants survive transient failures. Expired and revoked grants cannot dispatch calls or refresh past their deadline. Ambiguous writes cannot restore deleted access. A backend failure never causes a portal login loop.

**Required tests.** Race two replicas against a rotating provider with and without refresh tokens. Inject slow responses past lease or session expiry, owner crash, lost response, invalid grant, provider 403, PostgreSQL interruption, ambiguous commit, lease takeover, disconnect and replacement login. Verify unrelated writes and disconnect can proceed during a stalled provider call. Count exchanges and tool executions, including expiry during a continuation. A refresh never replays a dispatched call. Check reconnect guidance, lease telemetry and stored deadlines after each transition. Verify Cloudflare refresh when granted. If withheld, verify reconnection at expiry without requesting broader privileges.

## M11 — Sequential connections and logout

**Scope.** Complete the minimal management pages and guided one-at-a-time login with independent keep, skip, disconnect and reconnect actions.

**Acceptance criteria.** A user may finish with zero, some or all backends. Return the client code only after completion, including safe recovery if the client stops waiting while the wizard runs. The next visit distinguishes usable, expired and unverifiable grants. Portal logout invalidates the associated reference session across replicas and cancels pending actions while preserving independent valid backend grants in `backend_auth`. Direct Entra JWTs keep their own lifecycle. Disconnect atomically removes the user's shared grant, permissions and pending state for that portal and backend across all clients. Attempt supported provider revocation outside the transaction. Local removal survives provider failure. Fresh lists and stale calls reflect the change.

**Required tests.** Run multi-backend browser scenarios across replicas, including a failed middle provider, a second client, portal sign-out, repeated login, replacement account, concurrent tabs, revocation failure and clients with and without interactive extensions. Race logout and disconnect with callbacks, refresh and continuation. Check both storage areas, rejected stale writes and visible tools after each action. Confirm that replacing a backend account invalidates old client permissions.

Repeat M8's shared endpoint scenario with a controlled OAuth provider and independent browser sessions. Preserve distinct IDs, credentials, tool policies and session settings at one endpoint across the two portals. Sign out of A and confirm B's session still works. Sign back in and disconnect `alpha` on A for the first user. Verify both of that user's clients lose its grant and permissions, fresh lists omit its tools and stale calls cannot execute. Confirm A/`beta`, B/`alpha` and the second user's A/`alpha` still work with their own credentials.

## M11a — JSON Schemas and configuration examples

**Scope.** After M11, extend [configuration authoring](SPEC.md#configuration-authoring) using the existing [version 1 definitions](config/schema.json). Cover every application JSON example, update the README and configuration guide and add repeatable checks for schema drift. Keep the loader and deployment format unchanged.

**Acceptance criteria.**

- Opening an example selects the correct local schema for defaults, backend, policy or portal. Include both example graphs and the standalone Cloudflare and Atlassian backends. New files in the documented layout get the same support. Show how to associate schemas with a copied graph outside the repository.
- Completion and field descriptions guide authors through required and optional fields, authentication and policy choices, units, limits, inheritance and safe secret references. Invalid fields and values produce useful diagnostics. No remote schema retrieval, embedded editor keys or extra runtime mounts are required.
- Explain how to assemble and validate the examples with synthetic inputs. Distinguish structural diagnostics from the checks that require the startup loader and a complete graph.

**Required tests.**

- Resolve all schema references locally. Automatically discover every JSON file under `config/examples/`, fail on missing or incorrect associations and validate each against its intended kind. Check application JSON fragments from the operator guides inside representative files. Demonstrate completion and error reporting in an editor or its language service for all four kinds, including new and copied files outside the checkout.
- Compare schema and loader results on valid and invalid fixtures. Exercise wrong file kinds, versions, unknown and null properties, missing fields, incompatible auth and policy options, empty lists and numeric boundaries. Check advertised defaults against effective settings with and without overrides.
- Run `--validate` on the default and local graphs with isolated synthetic mounts. Repeat with each standalone backend added to the local graph. Confirm that duplicate properties, mismatched filenames, unresolved references and missing secrets still fail safely. Check examples and output for credential leaks.

## M11b — Portal mappings and tool policy

**Scope.** Extend [version 1 portal assignments](SPEC.md#configuration-and-routing) with ordered mapping objects. Implement independent prefixes and restrictive tool filters throughout configuration, discovery, dispatch and consent. Update the offline schemas, examples, README and configuration and client guidance. Keep one assignment per backend per portal and the existing grant ownership until M11e adds named connections.

**Acceptance criteria.**

- A string and an object containing only `backend` behave identically. Optional `prefix` inherits the backend code when omitted. Effective prefixes obey existing code rules and are unique within each portal. Optional `allow` intersects with allowed original names and `deny` adds exclusions. A mapping cannot override trust, credentials, limits, explicit denies or other backend settings.
- List, direct call, stale call, paging, continuation and browser choices use the same effective mapping. Bind approvals, pending work, cursors and continuations to relevant policy changes. Old approvals cannot authorize a broader mapping. Keep backend capacity accounting by trusted ID across portals. Preserve existing provider, header and workload isolation.

**Required tests.**

- Repeat M11a offline schema, editor, examples and loader checks, including embedded examples and `--validate`. Compare mixed shorthand and object graphs, empty assignments, unknown IDs, duplicates, prefix collisions and delimiters, null or unknown fields, attempted trust overrides, omitted and empty filters, allow-all and conflicting denies.
- Run two portals against the same controlled backend with different prefixes and subsets. Exercise fixed, relay and OAuth modes, direct and proxied callers and M7's distinct IDs at one URL. Check exact discovery and call traffic, denied direct guesses, stale paging and continuation after remapping, changed consent, no policy leakage and no replay.

## M11c — Common Entra return and browser handoff

**Scope.** Introduce [shared provider callback](SPEC.md#shared-provider-callbacks) routing, protected state and host-only handoffs for Entra sign-in and connections management. Update configuration, schemas, README, local HTTPS scripts, Compose, samples and registration guidance. Use isolated synthetic profiles until live verification in M14.

**Acceptance criteria.**

- Two portals using one trusted authority can use the same exact Web redirect with independent portal configuration. Support an independent callback host and an existing configured origin. Keep safe single-portal defaults where compatible and require explicit selection when ambiguous. The local profile uses `https://auth.mcpkoskino.test/signin-entra` on the proxy app. Keep `https://atlassian-mcp.mcpkoskino.test/mcp` unchanged. Document the user-confirmed registration without editing live registrations.
- Route via one-use opaque state and short-lived browser-bound first-party handoffs. Preserve Entra PKCE, nonce, issuer, tenant, audience and policy validation. Only the initiating browser can resume at the exact original portal. Serve no portal endpoints on a dedicated callback host. Keep client redirects, client state, discovery, reference redemption and portal sessions separate. Bound routing before state consumption and protect early failures.

**Required tests.**

- Repeat schema and graph checks. Exercise trusted HTTPS on Colima with loopback resolution, certificate verification for both names, safe upgrade, repeat setup and scoped teardown. Verify the empty local graph and existing Compose smoke tests. Reject forged hosts, aliases, forwarded headers, origins, return URLs and ambiguous routes.
- Use real browser navigation, controlled OIDC, two portals, concurrent tabs and two replicas. Complete both flows and verify the exact redirects and client state. Test denial, missing correlation, foreign browser, swapped or replayed state and receipts, stale configuration, cancellation, logout, expiry and unavailable PostgreSQL. Verify no exchange on invalid callbacks, no wrong-portal completion, no ambient shared cookies, and no provider credentials in handoffs, referrers or diagnostics.

## M11d — Shared backend returns and registration binding

**Scope.** Extend M11c to backend OAuth. Replace portal-derived callbacks and registration lookup with [issuer-safe returns](SPEC.md#shared-provider-callbacks) and protected registration reuse. Keep grants portal-scoped until M11e. Update schema and profile checks, README, local scripts, provider examples, deployment and recovery guidance.

**Acceptance criteria.**

- Use a common backend return on the configured HTTPS host (`auth.mcpkoskino.test` locally) for issuers advertising response issuer identification. Otherwise assign one distinct exact path per issuer across portals. Validate returned issuer and path before exchange or processing denial. No downgrade after a missing or incorrect response. Keep Entra routes separate.
- Protect and reuse compatible registration credentials by backend ID, trusted provider configuration and exact redirect across portals and replicas. Bind the actual registration to pending state and resulting credentials through refresh and revocation. Never substitute another registration after change or loss. Retire incompatible records safely and require reconnect. Preserve controlled provider failures and cancellation without damaging existing valid grants.

**Required tests.**

- Capture registration, authorization, exchange, refresh and revocation using two portals, two replicas, dynamic and preconfigured clients, issuers with and without advertised support and distinct backend IDs at one URL. Confirm reuse of compatible registrations and isolation of incompatible ones. Repeat schema, controlled HTTPS, Cloudflare and optional Atlassian fixture checks.
- Repeat M11c browser and failure cases for backend returns including callback during logout or disconnect. Test success and denial with present, missing, duplicated, mismatched and unadvertised issuer, wrong callback path, cross-flow substitution, changed binding, concurrent registration and lost responses. Count exchanges and inspect sanitized outcomes.

## M11d1 — Rename the application to MCPGateway

**Scope.** Apply the [product rename and upgrade rules](SPEC.md#product-rename-and-upgrade) after M11d review and before M11e changes grant ownership. Cover every repository-owned name and internal path. Update the README, deployment and client guides, examples and upgrade instructions with [D066](DECISIONS.md) compatibility details. Leave the checkout root to the user. Work only with isolated synthetic deployments.

**Acceptance criteria.**

- Use `MCPGateway.slnx`, root namespace `MCPGateway` and matching project, assembly, folder, test and host entry point names. Replace `mcp-koskino` with `mcp-gateway`. Update build and package references, scripts, configuration, schemas, containers, deployment examples, MCP identity, UI, probes, logs, metrics and traces. Use the new defaults on fresh installs. Account for all old spellings in tracked paths and contents.
- Preserve configurable domains, the exact local HTTPS origins, Entra IDs, registrations and redirects. Reuse existing profiles, secret and TLS mounts, Compose projects and volumes across the rename and a later checkout folder change. Document old and new variable precedence, path overrides, conflicts, scoped teardown and a non-destructive upgrade. No silent fallback to a new deployment, changes to real profiles or credentials, or external changes.
- Keep the Data Protection discriminator stable when the display name changes. Preserve PostgreSQL schemas and EF migration history, keys, protected records, sessions and logout across replicas. No reconnect, privilege changes or lifetime extension on account of the rename. Retain the later M11e cutover as a distinct operation.

**Required tests.**

- Build and run the renamed solution from a clean tree under an unrelated folder name. Run the full Release suite, formatting and dependency checks, M11a schema, editor and loader checks, Python tests and Colima Compose, HTTPS and deployment smoke tests. Check MCP initialization, new registration display name, health, browser pages, telemetry, docs links and sample commands. Search tracked paths and contents case-insensitively for `koskino`. Explain each remaining use by compatibility contract, external configuration or history.
- With temporary homes, exercise fresh and old profiles, legacy and new environment settings, explicit overrides and conflicts. Check graph, credentials, TLS and project identity reuse, volume continuity, repeated startup and isolated teardown. Verify the same exact redirects and authority checks. Ensure ambiguous setups fail safely without creating or replacing user data.
- Populate disposable PostgreSQL with the M11d build and controlled providers. Drain it and run two renamed replicas on the same stores, keys and old configuration. Check both migration histories and record continuity. Use pre-upgrade cookies, pending handoffs, reference tokens, grants and permissions. Confirm registration reuse, refresh, original deadlines, denial of replay and unauthorized access, logout and revocation across replicas. Scan evidence for seeded secrets.

## M11e — Named connections and portal permissions

**Scope.** Add optional OAuth `connection` to M11b mappings. Switch [PostgreSQL grants](SPEC.md#postgresql-grants-and-lifetime), wizard, management, gateway and refresh to shared named connections with [scoped access](SPEC.md#user-journey-and-client-consent). Update schemas, examples, README, consent, storage and migration guides.

**Acceptance criteria.**

- Omitted names and shorthand select `default`. Allow one portal to map the same backend under distinct names and prefixes. Use the exact Entra environment, principal kind, tenant, object, backend ID and name as ownership key. Retain one protected grant, account binding, issuer registration, refresh lineage, lease, version and deadlines per connection. Never imply different names prove different accounts.
- Require explicit approval per portal, verified client and current connection binding before any use. Retained connections need no second provider login when usable. Distinguish Keep, Skip, consent, withdrawal for one client, removal for a portal, logout, replacement and global disconnect. Show affected access before destructive actions. Enforce scoped cancellation and cross-portal fencing, including pending first logins. Preserve unrelated access and sessions.
- Perform an offline, fail-closed cutover. Retire old portal-bound grants and approvals without merging. Invalidate incompatible state and require reconnect. Preserve unrelated OpenIddict sessions and keys. Document drain, migration, checks before reopening, backup recovery and rollback without mixed readers.

**Required tests.**

- Repeat M11a schema checks with names, duplicate pairs, invalid header mappings and overlapping prefixes. Test empty and populated PostgreSQL upgrades, conflicting old accounts, interrupted migration, restart, restore and rollback. Prove no legacy access or stale work survives. Repeat deadline, protection, cleanup and outage checks across replicas.
- Repeat M8 and M11 isolation cases using explicit different names where earlier fixtures relied on portal isolation. Add shared-default and matching named cases across two portals with distinct filters. Include two accounts on one portal, another backend ID at the same endpoint, different principal and tenant, workload exclusion, direct and proxied clients including colliding IDs. Verify exact credentials and tool visibility before and after consent, mapping changes, scoped removals, logout, replacement and global disconnect.
- Race cross-portal refresh, expiry, withdrawal, cancellation, callbacks and continuations. Verify rotation once using the original registration from another portal, stale-result rejection, unchanged hard deadline and shorter TTL, provider refusal, failed revocation and no retry after ambiguous outcomes.

## M11f — Browser transaction isolation

**Scope.** Revise [browser locking](SPEC.md#concurrent-browser-operations) across the two PostgreSQL storage areas. Preserve cancellation and logout ordering with independent wizard transactions. Update README, storage and concurrency guidance. M12 retains the capacity fix and independent verification of R45.

**Acceptance criteria.** Keep is idempotent and cannot restore withdrawn access. Independent wizard steps and Finish avoid exclusive serialization behind unrelated grant work for the same principal. Use bounded short transactions with connection generation and version checks, consistent guard ordering and revalidation at mutation. Serialize logout against issuance without blocking unrelated work. Hold no locks over external I/O.

Apply the [final deadline and callback cleanup rules](SPEC.md#concurrent-browser-operations) across both schemas. A failed callback must cease to appear as pending after cleanup. Preserve independent sign-ins, grants, approvals and one-use guarantees.

Document the sole exception in the README and affected guides. Caller expiry during the authenticated shared Entra resume insert may leave a protected row with its original, elapsed deadline. A redirect to `/entra/resume` then returns 400 and requires restarting sign-in. This must confer no access or change any session, grant or permission. All backend handoffs still require rollback and no redirect on expiry.

**Required tests.** Use deterministic HTTP flows with simulated tabs, controlled providers and clocks, two local Kestrel replicas and real PostgreSQL. Synchronize at database barriers and confirm actual waits. Do not launch a browser.

- Stall one connection and verify independent Keep and Finish for the same and different owners and portals. Race two tabs, repeated forms, cancellation, scoped withdrawal, logout, global disconnect, replacement, cleanup, callback and refresh against issuance and redemption in both orders. Assert one-use outcomes, no stale writes except the expired Entra handoff above, no leaked leases or unbounded waits, and progress during provider stalls. Repeat storage and concurrency regressions.
- **R58.** Hold the final cancellation cutoff write across authority expiry for withdrawal, portal removal, disconnect, logout and callback replacement. Also let the original grant TTL expire during the replacement cutoff write and during the provider state insert for Connect. Pair each expiry case with an in-time success at the same barrier. Verify rollback across both schemas, no stale redirect, session change or provider revocation, and no reuse of consumed state.
- **R58 shared Entra return.** Compare the authenticated resume insert just before and after caller expiry. The in-time handoff must resume the wizard once. For a late insert, verify that any stored handoff retains the original deadline and any 302 leads only to HTTP 400. Confirm rejection before wizard access, no new authorization, code, token, session, backend login, grant or approval and unchanged existing access. In both cases verify one exchange and rejection of callback replay.
- **R59.** Keep another sign-in pending and hold the connection cutoff through the command timeout after a successful exchange. Verify bounded failure and rollback, then bounded cleanup of only the failed receipt when storage is available. Check the stored attempts and the other replica's Connections view. Verify the independent attempt remains usable, the original grant and approvals survive and replay cannot exchange or commit.

## M11g — Database cleanup after redeployment and expiry

**Scope.** Extend [PostgreSQL cleanup](SPEC.md#database-cleanup-after-redeployment-and-expiry) across both stores after M11e sharing and M11f concurrency changes. Include migrations, retention configuration, preview and offline maintenance, telemetry, README and the configuration, storage and interactive guides. See [D063–D065](DECISIONS.md) for proposed defaults.

**Acceptance criteria.**

- At a drained cutover, use only a complete, validated and authoritative configuration. Retire affected access before serving traffic. Automatically remove obsolete permissions and pending work, including callbacks and continuations. Reclaim credentials and leases when the last mapping of a backend and connection name disappears. Preserve other names, approvals, sessions, shared clients and compatible registrations still backed by trusted definitions. Retire removed portals' sessions and obsolete registrations. Re-adding an ID cannot restore old access.
- Clear expired grants, browser and backend state without request traffic. Prune eligible OpenIddict codes and tokens, then orphaned authorizations and finally unconfigured applications without dependents. Honor the configured retention period without extending authority. Preserve live state, necessary replay and cancellation records, keys and migration history. Use indexed, bounded and cancellable batches with safe progress across replicas and restarts. Report counts, lag, backlog and failures safely.
- Provide a read-only count preview. Support explicit offline preview and apply on the primary for final interactive detach and later sweeps. Keep direct-only startup independent of PostgreSQL. Explain recovery and what remains at providers and in backups. Cleanup makes no provider calls and preserves explicit disconnect, withdrawal and logout behavior.

**Required tests.**

- Use synthetic data on real PostgreSQL and two replicas. Upgrade a populated database. Deploy, remove and re-add a portal, client, mapping, named connection and backend in turn. Include two portals sharing a client and grant, different owners and names, empty mappings, changed trust and the last interactive portal. With workers stopped verify immediate denial, then prove selective physical removal, unrelated access, fresh consent or reconnect as appropriate and no provider calls from cleanup.
- Advance a controlled clock across grant, shorter TTL, one-use and OpenIddict retention boundaries with no requests. Check defaults, overrides and rejected settings. Exercise more than one batch and inspect indexes, bounds, progress and diagnostics. Race cleanup with renewal, issuance, redemption, logout, withdrawal, disconnect, replacement and cancellation. Verify revocation and replay protections and that delayed work cannot delete a newer generation or revive an older one.
- Compare preview and apply counts on an unchanged primary. Verify read-only preview and validation, repeatable offline detach, later cleanup and safe reattachment. Exercise incomplete configuration, stale replicas, failed startup, interruption, lock contention, database outages, rollback and stale restore. Check no unsafe deletion or revived access. Repeat simulated browser flows, storage and concurrency regressions and scan output and telemetry for seeded data.

## M12 — Replica resilience and capacity

**Scope.** After M11g resume the user-authorized [R45](REVIEW.md#r45--slow-grant-checks-can-occupy-every-reference-slot) fix and independent whole-milestone review. Reassess Done and Tested against the revised system. Preserve previous review evidence and [B005](DECISIONS.md). Apply concurrency and rate controls, time and size budgets, backpressure, health and drain rules. Measure the agreed workload against the shared PostgreSQL primary with controlled backends. Keep load and fault injection off live accounts.

**Acceptance criteria.** Replicas operate without affinity. A slow dependency cannot monopolize unrelated work. Overload is bounded, failures are visible and recovery preserves isolation. Reserve capacity for unrelated reference traffic through simultaneous browser and MCP stalls. Include Finish and every route that can wait directly or indirectly on a backend, including new callback handoffs, before consuming one-use state. Bound pool and lock waits and document actual per-portal and replica capacity. Publish fresh reproducible [two-replica measurements](SPEC.md#performance) with no numeric performance threshold.

**Required tests.**

- Load cold and warm lists, calls, continuations, mixed identities and simultaneous refresh through a balancer. Compare direct backend timings and separate reference validation from direct JWT costs. Measure isolated and combined PostgreSQL activity for OpenIddict, grant checks, lease contention, rotation and cleanup in both stores. Measure the effect of an M11g cleanup backlog under synthetic load and after worker interruption. Record query latency and volume, pool waits, locking, cleanup lag, saturation, throughput, latency distributions, resource use, failure rates and recovery time.
- Exercise restart, config cutover, traffic spikes, downstream hangs, collector loss, isolated access failures in each storage area, shared database unavailability, pool exhaustion and stale restore or failover. Verify readiness, bounded failure of dependent operations, isolation of unaffected paths and recovery without reviving consumed state, expired grants, revoked sessions or disconnected access.
- Repeat the full original M12 load and fault matrix and R42–R45 regressions after M11g. Simulate browser flows over HTTP alongside MCP traffic. Reproduce the original mixed grant stall with four Keep actions, 16 managed calls and 12 Finish forms for the same four owners, then different owners. Combine Connect, management, callbacks, receipts, sign-out, shared names on different portals, both bearers and independent reference discovery, fixed and other managed calls. Verify reserved capacity during the stall, prompt 429 with retry guidance on admission refusal, privacy headers, eligibility, partial lists, readiness, wait bounds and recovery. Confirm refused forms and handles remain usable once within their deadline. Count dispatches to exclude retries. Verify published bounds against measurements.

## M13 — Docker and OpenShift delivery

**Scope.** Complete Docker Compose profiles and OpenShift deployment examples for the same image, including ConfigMaps, ExternalSecret references, TLS, probes, protected key sharing across replicas, PostgreSQL migrations for both storage areas and rollout instructions. Include dedicated callback routing, DNS and TLS, trusted forwarding, common and issuer-specific returns, named mapping examples and an offline reconnect cutover.

**Acceptance criteria.** A local operator can configure and run the complete system with Docker alone. The target deployment consumes synchronized Secret files without embedding credentials or requiring the app to call a secret store. One PostgreSQL deployment serves both lifecycles with the existing mounts and protected key ring. Document and test migrations, configuration and secret rotation, scheduled cleanup, offline maintenance and safe restore before reopening traffic.

**Required tests.** Start clean with Docker Compose on Colima, verify mounted file permissions and callback URLs (including separate Entra and Cloudflare returns on `auth.mcpkoskino.test` and unchanged portal and client URLs), and exercise key and secret rotation across two replicas. Render and validate OpenShift resources and check arbitrary UID operation, target ports, route trust and missing-secret failure. Exercise upgrade and backup recovery with synthetic records in both storage areas. Verify cleanup preview, portal removal and offline detach using the shipped image and documented mounts. Verify migration refuses mixed generations, preserves unrelated sessions and keys and prevents any former writer from restoring access. Record any live cluster checks separately from manifest validation.

## M14 — Client and operator acceptance

**Scope.** Verify the integrated system and deliver minimal setup, troubleshooting and recovery documentation.

**Acceptance criteria.** Operators can onboard a portal and backend from examples, rotate secrets, recover safely and explain shared names, portal-specific consent, access removal, global disconnect and logout boundaries. Document the exact registered proxy Web redirect and backend registration requirements. Users can connect and invoke permitted tools with the agreed clients. Explain grant deadlines, automatic cleanup after redeployment, retention settings, offline detach, shared database outages, revocation after restore, continuation limits and the ban on transport replay. Publish a tested compatibility matrix and outstanding limitations, including supported input capabilities by protocol and client.

**Required tests.**

- Repeat the clean setup and full unfiltered suite. Account for every browser case deferred since M11f with fresh results. Run the controlled Playwright regressions across HTTPS origins and two replicas without affinity, including shared returns, registration reuse, named connections, consent, refresh and isolation between tabs. Stall one connection and verify independent Keep and Finish for the same and different owners and portals. A missing or blocked browser run remains outstanding.
- Run end-to-end sign-in, skip, filtered list, permitted read-only call, expiry, reconnect and disconnect with target clients, an independent protocol harness, the user-provided Entra test tenant and the [personal Cloudflare OAuth connection](SPEC.md#live-backend-acceptance). Verify real sign-in through `https://auth.mcpkoskino.test/signin-entra`, the exact registered Cloudflare return on that host and completion on the initiating portal with the original client redirect. Require fresh supervised evidence, minimum permissions and the exact M9 tool policy. Use controlled multi-portal fixtures to verify approval of a retained connection, named isolation and cross-portal refresh. Exclude personal data and tool output from evidence and telemetry. Report optional Atlassian results separately.
- Where feasible, observe one user completing an ordinary browser login under supervision, then overlapping sign-ins in two tabs or clients. Let the user handle authentication and consent. Check that each flow shows the intended portal and client and returns to the correct caller. Record only sanitized outcomes without credentials. This supplements the required live, controlled browser and deterministic checks. Keep load generation synthetic.
- Verify workload access to authorized noninteractive backends separately. Use controlled wire fixtures for continuation and failure cases independent of live backend support. Use synthetic records to rehearse removal of one shared mapping and the final interactive portal. Validate PostgreSQL-only deployment, cleanup and recovery instructions, logs, metrics and traces against those runs.

## M15 — Animated portal controls and interaction feedback

**Scope.** After M14, update [all portal screens](SPEC.md#animated-portal-screens), the shipped image, README, browser guidance and walkthrough. Replace the top scene with brief native CSS and SVG feedback on actual interactions. Preserve the existing flows and provider handoffs.

**Acceptance criteria.**

- Map every rendered state to its route, user action and one of five reusable designs. Use the **authorization wizard** for sequential consent, named sharing, replacement and impact across portals. Use the **authorization summary** for proxy Finish or Cancel and direct completion with relisting guidance. The **connections dashboard** covers sessions, direct client selection and confirmation, named connections and management. Reuse **action result** and **recovery** for outcomes, including rendered callback and handoff states. Keep steps recognizable within a consistent responsive layout. Include empty, pending, degraded, expired, refused, failed and mixed outcomes.
- Wherever the flow permits and the current interaction still authorizes the dashboard, show the action result there as a visible, accessible confirmation with updated connection status. After portal access removal or global disconnect, identify the connection, affected clients and portals, retained access and any provider revocation outcome. Keep dedicated results when needed, including sign-out, rendered cancellation and cases without an authorized dashboard. Preserve recovery instructions, separate consent decisions and required summaries. A notification never expands access, renews authority or repeats an action.
- Animate controls on interaction and show relevant flow or scope, for example by briefly highlighting a link from a client to the affected backend. Keep labels, status and consequences legible throughout. No top illustration, video, ambient loop, automatic scene, delayed action or implied approval. Remove Rive, its loader, runtime, obsolete assets, tooling, export instructions and unused browser permissions. Keep local sources, provenance and applicable notices for retained assets.
- Users can read the relevant identities, scopes, connection status and consequences and complete each action by keyboard or touch. Reduced motion is static. Missing assets and disabled scripts retain the full server-rendered flow. Page resources stay on the portal origin. Restricted callback recovery stays self-contained and static, with no portal identity, new routes or redirects. Preserve permissions, redirects, protocol replies, session and grant behavior.

**Required tests.**

- Smoke-test the packaged Docker image over HTTPS through shared return, Finish, redemption and logout. Verify local CSS and SVG loading, CSP and the absence of the old runtime. Capture traffic and check for third-party requests, sensitive referrers or data in asset URLs and diagnostics. Verify restricted recovery makes no asset requests.
- With controlled providers, inspect sanitized desktop and mobile captures of every state. Verify visible changes during actual keyboard, pointer and touch interactions and that motion ends. Check distinctive step themes, hierarchy, contrast, keyboard order, visible focus, accessible names and status text, long identities, zoom, wrapping and touch targets. Exercise reduced motion, disabled JavaScript and failed style and image requests. Confirm decisions remain visible and usable without motion.
- Automate coverage of all [35 desktop and mobile pairs](docs/portal.md#screen-inventory) and any added states, including results shown as notifications. Check notification visibility and accessibility, actual changes to approvals and pending requests, retained access, and local disconnect with provider revocation accepted or unavailable. Verify that stale, cancelled or unauthorized interactions cannot expose dashboard data or issue usable management forms. After visual edits, regenerate the gallery with `MCPGATEWAY_CAPTURES`. Check navigation and captions against the running UI.
- Limit individual discussions with the user to 01–11, 18 and 30. After 01–07, demonstrate 08 (named connections), 09 (client withdrawal), 10 (disconnect), 11 (mixed results), 18 (stale request) and 30 (shared replacement impact) on desktop and mobile. Show the real interactions where available.
- At the end of M15, present local interactive examples with synthetic data so the user can try each journey end to end. Match the running UI’s controls, feedback, transitions, notifications and outcomes. Use separate scenario controls to reach informational screens without adding portal actions. Check all 35 states and any added states in the examples on desktop and mobile. Complete the selected discussions, final interactive walkthrough and all required checks before marking M15 **Tested** or starting independent review.
- Repeat direct and interactive browser journeys across replicas, including zero and multiple backends, keep, approve, skip, withdraw, remove portal access, replace across portals, shared callback failure, cancellation, expiry, disconnect and logout. Verify issued codes, effective access, relisting and isolation. Retest hostile display values, CSRF, replay, origin, cookie, caching and referrer protections.

## M15a — Cloudflare portal and MCPGateway local names

**Scope.** After M15 review, complete the [local naming migration](SPEC.md#local-names-and-cutover) across the product, development and deployment setup, tests, current documentation and walkthrough. Supersede the local name and origin choices in M3a–M3b, M9, M11c–M11d1 and M13–M14. Preserve their evidence and the M15 walkthrough requirement.

**Acceptance criteria.**

- Use portal ID `cloudflare-mcp`, file `portals/cloudflare-mcp.json`, resource `https://cloudflare-mcp.mcpgateway.test/mcp` and callback origin `https://auth.mcpgateway.test`. Align issuer, discovery, clients, fixture routing, provider callbacks, controlled profile and TLS paths, Compose, ConfigMap keys, mounts, Routes and operator examples. Keep production domains configurable, the empty catalog usable and backend `cloudflare` independent of portal naming. Preserve the actual Cloudflare and optional Atlassian integrations.
- Update the README and linked guides with ordered commands, expected results and rollback. Have the operator stop the relay, identify the installed profiles and project IDs, drain writers, back up outside mounts and stage the complete graph with matching filenames, IDs, hosts, origins and references. Preserve overrides, unrelated portals, secrets, keys and the existing primary and volume. For changed bindings follow [offline publication](docs/grant-storage.md#publish-a-change) with independent validation, preview, checked receipt, apply and recheck. Never use destructive teardown to migrate a retained database. Explain when to sign in, reconnect and approve again.
- Guide the user through scoped removal with the original profile, certificate and trust marker, staging and testing the new leaf, resolving both names to `127.0.0.1`, verifying trust and the loopback relay, and updating client MCP URLs. Require the proxy application's Web redirect `https://auth.mcpgateway.test/signin-entra`. Verify the Cloudflare redirect `https://auth.mcpgateway.test/signin-backend` when issuer identification is advertised, otherwise the exact issuer-specific path from `--validate`. Preserve the independent client return, Entra IDs and API audience. No automatic changes to user installations, trust, registrations or the checkout root.
- New cookies use current branding. Existing valid sessions can still sign out on unchanged origins. Reject mismatched profiles and bindings without falling back to previous addresses or transferring access. Document each necessary [compatibility exception](SPEC.md#product-rename-and-upgrade).
- Deliver a refreshed walkthrough from the renamed fixtures. Include all [35 desktop and mobile pairs](docs/portal.md#screen-inventory) and any added states. Reconcile navigation, captions, interaction examples and screen text with the shipped UI. The restricted callback still omits portal identity.

**Required tests.**

- Run the full Release and formatting checks, offline schema, editor and loader checks, Python profile, Mac simulation and provider tests, Colima Compose and HTTPS smoke tests, deployment delivery and OpenShift render checks. Verify the packaged portal and both TLS names, exact discovery and redirects, origin and host rejection, direct and interactive access and an independently configured domain.
- Exercise fresh and populated installations with synthetic data. Test ambiguous roots, overrides, old and new TLS directories, mismatched leaves, interrupted steps, retries, scoped removal and rollback. On two replicas, verify reuse of the key ring and volume, logout and continued access for unchanged bindings, retirement of changed bindings, rejection of obsolete handoffs and successful fresh approval. Verify no unrelated state changes or credential disclosure.
- With user supervision, verify both new names and trusted TLS, the registered Entra return, metadata-selected Cloudflare registration and return, original client redirect, filtered list and permitted read-only call under [minimum permissions](SPEC.md#live-backend-acceptance). Record sanitized results separately. Missing user setup or consent blocks live verification. Prior evidence and controlled runs cannot establish it.
- Regenerate the walkthrough from controlled browser runs with `MCPGATEWAY_CAPTURES`. Inspect every rendered pair, including wrapping, zoom, action scope and cross-portal labels. Verify native interaction feedback and reduced motion. Check all gallery links and make the refreshed walkthrough available to the user. Run `git ls-files | grep -Ei 'atlassian-mcp|koskino'` and `git grep -inE 'atlassian-mcp|koskino'`. Check generated files, images, logs and rendered pages separately. Require zero unexplained matches, stale active names or private data. Preserve dated records and genuine third-party URLs.

## M15b — User-managed named connections

**Scope.** After M15a review, add [user choice](SPEC.md#user-managed-named-connections) to interactive backend authorization, management, storage and tool access. Update local schemas, sanitized examples, README, configuration, consent and migration guides and the walkthrough. Preserve fixed mappings. [D082 and D083](DECISIONS.md) remain pending user review.

**Acceptance criteria.**

- Only opted-in OAuth mappings accept user choice. Require stable administrator-assigned IDs unique within the portal. Preserve prefix uniqueness and prevent duplicate backend/name assignments per owner in that portal, including fixed mappings. Administrators control eligibility, creation, backend access and tool permissions. Creation requires explicit enablement, policy and a positive finite cap per owner and backend across portals. No numeric default.
- In direct and proxy flows, let the user choose an eligible existing connection, enter a valid new name and authenticate independently when allowed, or Skip under the existing rules. Show the account when known, affected mapping, clients, access and sharing. Confirm switch impact separately from global replacement or disconnect. Keep per-client consent before redirects and use.
- Remember one choice per owner, portal and mapping across clients only after successful authorization and consent. A switch atomically retires prior approvals and pending work just for that owner's mapping. Every client needs fresh consent for the new binding. No silent fallback or transfer of authority. Skip, denial, failure and cancellation preserve existing choices and approvals.
- Atomically enforce name and slot reservations across replicas. Count live user-created connections, including unselected ones, and active reservations once each. Exclude fixed names and prevent creation over them. Release failed, cancelled and expired reservations. Preserve grants when lowering the cap. Enforce expiry, disconnection, policy changes and retirement on access and writes. Preserve reachable grants and unrelated access through cutover and cleanup.

**Required tests.**

- Repeat M11a offline schema, editor and loader checks and `--validate` on fixed and selectable examples. Reject incompatible modes, missing or duplicate IDs, ambiguous prefixes, invalid names, invalid limits and creation enabled without an explicit policy and cap. Verify fixed shorthand, `default`, explicit names, filters and existing approvals on upgrade.
- With controlled HTTPS providers and two replicas, start with the same Entra user approved for `Y/default` in R. In X, which maps Y and Z, create `Y/mynewone` with another provider account. Verify X remembers it for Y across clients. Check that R keeps its grant and approvals and Z stays unchanged. Reuse an eligible grant without provider login. Check relisting, actual credential selection, calls, refresh and continuations. Test other owners, tenants, direct and proxy clients, workloads and policy denials, including forged selections, disabled creation and attempts to create over fixed names.
- Race duplicate names, competing mappings and the final slot across tabs, portals and replicas on real PostgreSQL. Verify one winner per conflict, independent owners and exact counts. Lower the cap and verify that new creation stops at or above it while existing grants survive. Check release and reuse after failure, cancellation, disconnect and expiry. Reject late or replayed callbacks after slot reuse. Hold no locks over provider calls.
- Race a switch against changing impact, another switch, logout, withdrawal, refresh, replacement and disconnect. Reject stale forms, callbacks, cursors and continuations, including after switching back. Verify Keep, Skip and same-choice reuse preserve independent approvals. After a switch require fresh consent per client, reject stale access and verify no fallback. Exercise policy tightening, mapping removal, last eligible mapping retirement, cleanup preview, interrupted migration, re-addition, rollback and restore. Verify no retired authority returns.
- Extend the M15 desktop and mobile gallery with selection, creation, limits, conflicts, switch confirmation and outcomes. Inspect all pairs and interaction examples under M15 accessibility, fallback and privacy checks. Check links, update the inventory and make the walkthrough available to the user.

## M15b.1 — Connection management UX simplification

**Scope.** After M15b review, simplify [connection management](SPEC.md#connection-management) on the dashboard and in the authorization wizard. Update the README, interactive guide, portal screen inventory, tests, local walkthrough and desktop and mobile captures. Keep unrelated UI and backend behavior unchanged.

**Acceptance criteria.**

- Each compact dashboard card identifies the backend, connection name and status. A stable **Manage** disclosure contains details and available actions. Opening or closing it never changes the control's meaning. Preserve independent management of fixed, selected and retained names.
- In both views, briefly explain **Remove portal access** and **Disconnect everywhere** wherever eligible. Replace the former “Disconnect all clients” wording. Each action opens a dedicated confirmation dialog identifying the connection, affected clients grouped by portal, counts where known, pending sign-ins and unaffected access. Portal removal preserves the saved connection and other portals. Global disconnect covers only this user's named connection across portals and explains provider revocation.
- Place **Cancel** next to a red confirm button bearing the specific action label. Opening, cancelling and dismissing have no effect on access, pending actions or the authorization journey. Provide accessible names, keyboard operation, visible focus on entry and focus return on dismissal. Keep motion subtle and brief, static under reduced motion. Provide equivalent confirmation and cancellation without scripts or assets.
- Preserve the existing eligibility, consent, impact checks, one-use forms, confidentiality and outcomes. Keep client withdrawal, replacement, switching, Skip, wizard cancellation and session actions distinct and available in their existing contexts.

**Required tests.**

- With controlled HTTPS providers across two replicas, exercise both actions on the dashboard and in direct and proxy flows. Compare the dialog and outcome with actual approvals, pending work, retained grants and effective access. Include multiple portals and clients, no local approvals, pending first sign-in, fixed and selectable mappings, independent names and provider revocation accepted or unavailable. Verify cancellation and dismissal leave the original interaction usable and cause no submission or provider call.
- Change approvals or start another sign-in before confirmation and verify stale impact cannot authorize a broader change. Repeat replay, browser binding, expiry and unauthorized result checks. Retest consent, switching and retention, including isolation of other names, owners and portals.
- Run the unfiltered suite and M15 packaged HTTPS, privacy, accessibility and fallback checks. Exercise keyboard, touch and pointer use, focus, zoom, long identities, reduced motion, disabled JavaScript and failed assets. Regenerate the gallery with `MCPGATEWAY_CAPTURES`. Inspect every desktop and mobile pair, including expanded management and both dialogs. Check links and match the local synthetic walkthrough to real controls, transitions and results at both widths. Make it available to the user.

After M15b.1 passes independent review, pause until the user resumes before starting M15c.

## M15c — Direct application names, access review and safe redeployment

**Scope.** After M15b.1 review and the user's instruction to resume, clarify [direct application requests](SPEC.md#direct-application-requests) on screen 05 and in the subsequent consent flow. Ensure [portal, proxy and backend changes](SPEC.md#configuration-changes-across-deployments) work across restarts and offline publication on a populated installation. Update request handling, version 1 configuration, local schemas, sanitized examples, README, configuration, client, deployment and storage guides, portal guidance and walkthrough. Preserve the earlier walkthrough and dated verification evidence.

**Acceptance criteria.**

- Administrators may map verified Entra calling application GUIDs to a `displayName`. Show the configured name with the full verified GUID visibly beneath it, or the GUID alone if unknown. Render names as text. Never look up names in Microsoft Graph or trust client hints. Labels have no effect on policy, selection identity, consent, stored permissions or tool access.
- Use **Applications requesting access** and **Review access**. Explain why discovery or listing created each request, how to check the application ID and that review opens a separate decision for each connection. Selecting and submitting an application grants no access. Keep explicit per-client approval for fixed and user-selected connections.
- Without an `interactiveOAuth` backend mapping, create no pending direct requests and offer no selection or prompt, even with portal OAuth enabled. Reject stale selections. Keep portal sessions, sign-out and permitted header tools available. Mixed portals still offer review for their OAuth mappings, including when no tools are yet visible. Preserve workload and proxy behavior.
- After deployment, discovery, pending requests, both consent flows, listing and calls reflect the current configuration. Adding or restoring an OAuth mapping requires fresh per-client consent. Retire obsolete wizard work on the affected portal, including pending direct requests. Keep valid sessions, choices and approvals for unchanged bindings. Never reuse an invalid selection or transfer access to another mapping.
- Apply M11e, M11g and M15b retirement rules across portals. Preserve compatible, reachable grants with their deadlines, even when unselected. Require reconnect after loss of the last eligible mapping or incompatible backend changes. Preserve unrelated configuration, clients, registrations, keys and database state. Rejected changes cannot retire valid access. Interrupted publication blocks reopening until resolved. Restart, reapplication and rollback cannot revive retired authority.

**Required tests.**

- Repeat M11a offline schema, editor, loader and `--validate` checks with and without names. Exercise invalid and duplicate GUID keys, missing or blank names and two applications sharing a name. Verify omitted configuration remains valid.
- Exercise authenticated `initialize`, `server/discover` and `tools/list` on empty, header-only, OAuth-only and mixed portals with controlled HTTPS providers. Check stored requests, rendered choices and submissions. Test portal OAuth enabled without OAuth backends, removal of the last OAuth mapping, a mapped but empty catalog, sign-out and permitted header calls without browser approval.
- On two replicas verify GUID fallback, equal names, renamed labels and untrusted client names. Keep different users, portals, applications and an identically named proxy client isolated. Check expiry, replay, explicit approval, Skip, relisting and actual tool access before and after consent. Confirm no directory lookup.
- With controlled HTTPS providers and two replicas, keep the same PostgreSQL primary and keys across deployments. Start with a header-only interactive portal X and a second portal R with live approvals for `Y/default`. Add fixed `Y/default` to X and approve it independently. Add selectable Z only to X and approve a named connection. Remove Y from X, remove Z as X’s last OAuth mapping, then re-add both. Check that R stays authorized, X can reuse Y only with fresh consent and Z requires reconnect. Verify header calls and sign-out throughout. Distinguish this case from disabling the last interactive portal.
- Before and after each change compare the mounted graph, OpenIddict and `backend_auth` records with actual direct, proxied and workload results. Check request creation and consumption, remembered choices, sessions, approvals, tool names, calls without relisting and outbound credentials. Seed pending work before cutover. Reject stale forms, callbacks, reservations, cursors, continuations and late writes without unintended provider traffic. Verify unaffected users and clients retain access.
- Contrast unchanged restarts, equivalent shorthand and label-only edits with reordering, prefix or tool policy changes, tightening and restoring eligibility, removing a proxy client, changing the portal origin or proxy identity and changing a backend destination or OAuth registration shared across portals. Verify which revisions survive, when pending requests must restart, which clients must approve again and when credentials must be replaced. Check rollback and reuse of retired IDs.
- Rehearse the [M13 procedure](docs/deployment.md#change-a-deployment) with the packaged Compose image and retained volume. Validate an independent complete graph, drain and fence writers for binding changes, preview, check the receipt, apply and preview again. Verify readiness and access on one replica before scaling out. Compare counts on unchanged data and check immediate denial separately from bounded cleanup in both stores. Reapply with fresh preview and verify no duplicate state or further retirement absent expiry. Render and validate the corresponding OpenShift mounts and maintenance Job. Report any live cluster evidence separately.
- Exercise invalid configuration, a partial mount, an unpublished binding change and a stale receipt. Verify no change to accepted bindings or live records. Interrupt apply, reject startup and other targets, resume the same target, then publish the earlier graph as a new change. Verify stale replicas cannot resume database work and delayed cleanup cannot erase newer state.
- Refresh the desktop and mobile walkthrough, including 05, subsequent review and the empty portal. Replace the obsolete empty selection receipt on 29 with evidence that no request appears. Update the inventory, examples and client verification steps. Inspect keyboard and touch selection, visible IDs, long and markup-like names, zoom, reduced motion and failed assets under M15 checks. Verify gallery links and make the walkthrough available to the user.

## M15d — Optional HTTP hooks for tool calls

**Scope.** After M15c review, add [per-backend HTTP hooks](SPEC.md#http-hooks-for-tool-calls) around each authorized `tools/call` exchange. Update version 1 validation, local schemas, sanitized examples, README, configuration, client and telemetry guides. [D084 and D085](DECISIONS.md) remain pending user review.

**Acceptance criteria.**

- Omitted hooks produce no hook traffic or change to existing behavior. Support `hooks.before` and `hooks.after` independently, including different endpoints. Only backend definitions can set them. POST JSON over HTTPS with existing destination, private access and connection checks. Bound time and response size. Never follow redirects or retry.
- After normal access, tool and request checks, submit the dispatch ID, portal and backend IDs, original tool and arguments to the configured before hook. Recheck authorization and deadlines before sending the tool request. For a complete correlated MCP response, submit the same fields and validated output or a safe error or input-required indication to the configured after hook. Gate output and continuation on its decision. Apply both rules independently on every round.
- Only HTTP 2xx with a valid JSON boolean `success` of `true` permits progress. Require a safe `message` for `false`. A failed before hook prevents dispatch. A failed after hook withholds all output, metadata and continuation state. Stop processing and return only a stable MCP error code and safe hook message or generic fallback when possible. Never override policy, modify messages, imply rollback or repeat a tool action.
- Document both payloads, the additional disclosure of sensitive tool data to trusted endpoints, timeout and failure behavior, error codes and how to investigate a suppressed result. Keep credentials, raw headers, internal metadata, continuation state and form data out of hook requests. Observe stage, latency and outcome without logging payloads, URLs or hook messages.

**Required tests.**

- Repeat M11a offline schema, editor and loader checks and `--validate` for existing, before-only, after-only and combined examples. Reject invalid or misplaced settings and unsafe destinations. Verify connection-time address checks, private access restrictions and isolation from other backend credentials.
- Capture hook and backend traffic with controlled HTTPS services for both MCP versions, JSON and SSE, and direct and proxy callers. Check exact payloads, ordering and counts with neither, either and both hooks. Verify unchanged allowed results and sanitized backend errors. Cover identical client request IDs on concurrent calls, separate backend IDs at one destination, different portals and named connections. Confirm no hooks on negotiation, discovery, listing, authentication, browser actions or a call rejected locally before dispatch checks.
- At each stage cover allow, explicit denial, non-2xx with and without safe messages, a redirect, empty, malformed, duplicate or mistyped fields, missing or unsafe messages, oversized and truncated replies, transport failure, timeout and cancellation. Verify a non-2xx cannot allow even with `success: true`. Inspect the complete client error and count actual tool effects. Require zero dispatches on initial refusal, exactly one for a completed exchange blocked afterward, no further dispatch or result leakage and no retries. A lost backend response cannot trigger an after hook.
- Exercise state-only and form continuations across replicas. Require fresh dispatch IDs and decisions each round, unchanged cumulative limits and no exposed prompts, reusable state or further round after a hook blocks the response. Race a delayed before hook against expiry, cancellation and withdrawal on another replica. Reject stale access and obsolete continuations after configuration changes. Verify unrelated backends remain usable during hook stalls.
- Seed credentials, request and result markers, form values and hook diagnostics. Check captured traffic, errors, logs, traces and metrics for unintended disclosure on success and failure. Verify documented safe messages and operational signals.

## M15e — Version 1 configuration core

**Scope.** Implement the approved [version 1 contract](SPEC.md#final-configuration-schema-and-examples) after M15d. Replace the unreleased format in the host, runtime, schemas, tests, tooling and all shipped assets. Assume a first installation with an empty database under [D107 and D109](DECISIONS.md). Exclude upgrades from the previous JSON format and its published portal and mapping state. Preserve known client registration and both M15d hook stages through the transition. Introduce automatic inbound registration in M15f, upstream application tokens in M15g, additive named hooks and expanded upstream authentication in M15h, and the complete authoring suite in M15i.

**Acceptance criteria.**

- Separate host `appsettings` files and .NET environment and CLI precedence from the single deployment-assembled graph. Resolve `ConfigDirectory`, `SecretDirectory`, `TrustedProxies`, `OpenIddict.MinimumPruningAge` and telemetry consistently. Read once at startup. Support read-only mounts and secret references without hot reload or a search for alternate inputs.
- Apply the [host trust rules](SPEC.md#final-configuration-schema-and-examples) after layering. Omitted `TrustedProxies` inherits lower values. With no setting anywhere, trust all immediate peers. Ship no implicit `[]` in base settings. Explicit `[]` trusts none. A nonempty list permits only the exact bare IPs listed. Reject invalid inputs. Preserve these distinctions in routing, validation, maintenance and published bindings.
- Explain in the README and configuration and deployment guides that any direct caller can supply forwarded host and scheme under the permissive default. Show restricted network access through a sanitizing ingress, exact IP allowlists and explicit `[]` for direct HTTPS. Align shipped profiles and commands with their intended trust, including local HTTPS and offline publication at cutover.
- Require version 1 only in `defaults.json`. Use lowercase kebab-case filename IDs, plain references and typed aliases in supported fields and URI positions. Resolve the entire graph, inherited settings, lists, units and bounds. Reject old and mixed shapes even when marked version 1, invalid references, unsafe destinations and unsupported combinations. Supply no compatibility parser or converter.
- Compose reusable Entra registrations, [complete policy rules](SPEC.md#reusable-entra-policies), known MCP clients and backends per portal. Enforce audience union and broker inference, opt-in portal OAuth, exact delegated caller semantics including `$proxy`, derived authorities and redirects, separate client approvals and M15c display names. Preserve independent direct access and known client flows.
- Support inline, referenced and `use` authentication for `oauth`, `headers` and `relay`. Permit only applicable scope replacement and distinct extra fixed headers. Support guarded automatic issuer discovery, inferred pre-registration, explicit registration variants and mutually exclusive file or environment secret references. Retain the [relay restrictions](SPEC.md#backend-authentication-modes) and avoid silent credential fallback.
- Use object mappings, fixed and selectable connections, derived public names and whole-name case-sensitive patterns on [lists and calls](SPEC.md#catalog-and-invocation). Preserve quotas, eligibility, consent, refresh, original operation budgets and continuation protections. Prevent collisions, ambiguous names and selection changes from routing calls to a different account.
- Replace checked-in inputs and all active readers and writers, including build scripts, profile tooling, deployment and publication commands, packaged examples and fixtures. Document first installation in the README and affected guides. Remove only the M15e conversion of pre-redesign selectable assignments and prefixes, its conflict resolution, dedicated tests and upgrade instructions. Add no installation marker, legacy database detection, compatibility bridge or automatic reset. Leave user files and credentials untouched.
- Within v1 derive revisions from effective bindings across references. Preserve [publication, retirement and rollback guarantees](SPEC.md#configuration-changes-across-deployments), both EF migration histories, key protection and storage safeguards. Keep ordinary checks for incomplete or inconsistent v1 publication.
- **Applies at every step through M15i.** Keep shipped examples, local schemas, editor support, loader, host `--validate`, deployment tooling, README and relevant guides aligned and working. Retain prior test coverage and behavior except where explicitly superseded. Reject unimplemented features and avoid partial activation. Keep example commands runnable offline with synthetic local inputs. Mark live prerequisites separately.

**Required tests.**

- At every step through M15i run the applicable [solution and verification suite](SPEC.md#verification), including unfiltered browser regressions. Extend the [M11a checks](#m11a--json-schemas-and-configuration-examples) and [documented schema suite](README.md#verify-from-source). Check offline editor completion, guide fragments in context, every current example and the actual host's `--validate` on assembled inputs. Compare effective settings with observed behavior. Check diagnostics, tracked assets and captured output for secrets and private data.
- Exercise omitted, inherited and explicit values, invalid and overflowing units and budgets, wrong or duplicate fields, nulls, invalid filenames, legacy and mixed layouts, unknown or mistyped aliases, misplaced `$proxy`, empty audiences, incompatible scopes, ambiguous inference, missing or unsafe inputs and unresolved references. Confirm startup and validation agree. Check host overrides, read-only mounts, restarts and rotation, including separate pruning, storage and grant deadlines.
- Compare all three `TrustedProxies` modes in shipped settings, startup, actual `--validate` and offline publication. Test higher-layer omission, explicit clearing, indexed environment and CLI overrides, malformed or sparse inputs, nulls, wildcards and CIDR rejection. Verify distinct revisions for different effective trust, stable revisions for equivalent lists and publication when switching from explicit `[]` to omission within v1.
- On real HTTP and HTTPS requests, prove an arbitrary peer can supply `X-Forwarded-Host` and `X-Forwarded-Proto` under omission, no peer can override either with `[]`, and only matching peers can with a list. Exercise each field alone and together. Check duplicate, empty and chained values, unrelated forwarding headers, unknown hosts, HTTPS, Origin, canonical URLs, exact callback routes and access control. Retain direct TLS and ingress smoke coverage with explicit trust.
- Run the shared Engineering and Partners example with registered clients, first alone and then together. Verify tenant and `organizations` authorities, changed exact callbacks, complete-rule OR, explicit and omitted delegated callers, allowed and denied workload and user access, GUID labels, separate client consent and isolated filter changes. Test direct JWT access without the broker.
- Capture controlled discovery, registration, token and MCP traffic for automatic and explicit variants. Check same-origin and explicitly trusted separate issuers, safe failures, profile reuse, replacement scopes, noncolliding additions, conflicting header destinations, both secret sources and relay protections. Reject prohibited overrides and plaintext secrets. Preserve exact credential destinations, M15d hook behavior and no replay.
- Test exact, `*`, `?`, case, empty and combined allow and deny rules, narrowing only, duplicate and oversized names, derived codes and actual named selections. Compare list and direct call decisions, including after switches, expiry, revocation and rollback. Repeat M15b eligibility, reservation and consent races. Verify case-insensitive uniqueness of complete prefixes for fixed and selectable connections across replicas. Verify stale names, forms, cursors and continuations cannot reach obsolete bindings. Check affected walkthrough states on desktop and mobile.
- Run shipped setup, profile and packaged Compose checks in isolation. Render and validate OpenShift resources and mounts. Check interactive v1 setup on an empty database and rejection of old and mixed JSON. Retain independent schema migration and storage checks.
- Populate both stores on definitive v1 and repeat the [M15c matrix](#m15c--direct-application-names-access-review-and-safe-redeployment) within v1 with two replicas and retained keys. Include shared edits, equivalent forms, preview and apply, interruption, stale writers, cleanup, backup, restore and rollback. Verify equivalent bindings retain selections, approvals and original deadlines, unrelated access survives redeployment and expired or retired authority never revives. Check invalidation after possible data loss.

**Remaining verification under D109.** Reuse applicable M15e results for unchanged behavior. Rebuild and rerun checks affected by the removal, including current v1 selectable publication, consent, prefix isolation and affected guide checks. Keep independent storage tests intact. Skip pre-redesign state rehearsals. Have the independent reviewer confirm the remaining v1 criteria against current changes and prior evidence and record the disposition of R90.

After M15e passes independent review, pause until the user resumes before starting M15f.

## M15f — Automatic MCP client registration

**Scope.** After M15e review, extend the inbound [OAuth broker](SPEC.md#mcp-client-registration) for public clients without requiring a local entry for each. Keep Entra registration, direct JWT access and outbound backend OAuth independent.

**Acceptance criteria.**

- Default `clients.allowRegistration` to true on broker-enabled portals, including when no client list is supplied. With false require a nonempty `clients.registered` list and accept only listed clients. Keep the broker off by default. Advertise only supported methods on the correct portal.
- Honor registered clients and pinned constraints first. Support public CIMD with guarded metadata and older clients through DCR. Validate the selected redirect without rejecting a permitted numeric loopback entry because the document also lists localhost. Preserve the pre-registered exact localhost exception. Never use another method to bypass a rejection.
- Retain public client identity, code, redirect, resource, PKCE S256, explicit per-client consent and session isolation across replicas. Bound and rate-limit automatic registration and principal creation. Clean unused records without abandoning active dependencies. Retire access after incompatible changes without revival. Document limits, trust, deployment changes and tested client behavior.

**Required tests.**

- Repeat the M15e recurring checks, including validation for omitted, empty, explicit, disabled and inconsistent registration settings. Compare discovery and actual authorization on two portals sharing definitions. Exercise direct JWTs with the broker off and on.
- Use controlled HTTPS and browser fixtures for pre-registration, pinned documents, public Pi and OpenCode style CIMD with numeric and localhost entries, and older DCR clients. Check valid numeric redirects, permitted fixed localhost, invalid alternatives, unsafe destinations, malformed documents, provider unavailability and exact redemption. Verify no fallback bypass, client impersonation or misplaced credentials. Distinguish controlled compatibility from observed live client evidence.
- On two replicas check one-use authorization, S256, consent, same-name clients, registration isolation, concurrent demand, admission limits, cleanup, disabling registration, removal and rollback. Preserve valid unrelated sessions and shared grants while preventing retired clients from regaining access. Check redaction and bounded storage.

## M15g — OAuth client credentials for backends

**Scope.** After [M15f](#m15f--automatic-mcp-client-registration) review, add [OAuth client credentials](SPEC.md#oauth-client-credentials-for-backends) for upstream MCP servers under the agreed configuration contract. Extend [M6](#m6--single-backend-and-explicit-headers) to allow workloads to use gateway-owned application tokens. Keep incoming client authentication independent.

**Acceptance criteria.**

- Select `clientCredentials` inline or through a shared profile per backend with a trusted HTTPS issuer, explicit `clientId`, exactly one file or environment secret reference and explicit upstream scopes. Validate discovery and issuer identity. Apply transport safeguards to metadata and token requests. Send the secret only to the trusted token endpoint and the resulting bearer only to that backend’s MCP endpoint.
- Every caller authorized by portal policy, mapping and tool rules acts upstream as the configured application. Cover app-only workloads and delegated callers using direct Entra or broker tokens. Never exchange or relay their incoming tokens. Skip backend login, user grants, refresh tokens, named connections and direct application review for this mode. Preserve interactive consent on other mappings and exclude workloads from human grants.
- Bound the cache and concurrent token requests. Coalesce demand for the same effective backend registration and revision. Reacquire on demand with an expiry margin and isolate different registrations, backend IDs and revisions. Discard obsolete results after publication or rotation. Recheck access after waits and on each dispatch. Preserve policy, tool filters, hook decisions, continuation limits and caller isolation.
- Fail closed on missing credentials, invalid metadata, unusable tokens or provider errors. Preserve healthy backends. Return safe diagnostics without a portal login challenge or credential fallback. Never retry transport failures or replay dispatched tools after refusal, expiry or token replacement.
- Update the README, [configuration guide](docs/configuration.md), schemas, editor help, validation, deployment guidance and [examples](config/examples/). Document shared application authority, least privilege, secret provisioning, rotation, restart and publication, cache scope across replicas and safe troubleshooting. Show Reports and Analytics sharing a reporting profile and application while targeting different APIs with `use` scope replacement. Include synthetic file and environment examples and an Entra example with a tenant-specific issuer and upstream API `/.default` scope.

**Required tests.**

- Repeat the [M15e](#m15e--version-1-configuration-core) recurring checks. Exercise both secret sources with disposable inputs. Reject missing, empty, conflicting or inline credentials, invalid issuer, client or scopes, mixed auth modes and connection settings. Check startup and validation diagnostics for disclosure.
- Capture discovery, token, MCP and hook traffic over controlled HTTPS with two replicas and no affinity. Check `grant_type=client_credentials`, application identity, target scopes and exact credential destinations. Verify lists, calls without a prior list and denied access for workloads, direct delegated users and brokered clients. Check backend and mapping filters, mixed portals, absence of user grants and wizard steps for this mode, and unchanged consent for interactive connections.
- With a controlled clock, measure token request counts during simultaneous demand, cache hits, expiry and recovery. Verify bounded coalescing for the documented cache scope. Exercise two registrations at one endpoint and a shared reporting profile across two destinations with distinct scopes, secret rotation, delayed issuance, restart, publication, rollback and stale replicas. Reject retired authority, stale continuations and cross-caller cursors. Check unrelated mappings stay usable.
- Exercise both supported MCP versions, before and after hooks and negotiated continuations across replicas. Inject issuer mismatch, unsafe destinations, redirects, malformed and expired token replies, provider refusal, timeout, cancellation, lost tool responses and backend rejection. Verify safe errors, healthy partial catalogs, exact dispatch counts, no automatic retries and no replay after reacquisition. Scan captured requests, client replies, persistent state, logs, traces and metrics for misplaced seeded secrets, tokens and provider diagnostics.

## M15h — Reusable hooks and upstream authentication combinations

**Scope.** After M15g review, extend [HTTP hooks](SPEC.md#http-hooks-for-tool-calls) and [backend authentication](SPEC.md#backend-authentication-modes) under version 1. Keep hook trust, credentials and authorization independent from backend and caller credentials.

**Acceptance criteria.**

- Define reusable hooks by filename under `hooks/`. Compose optional ordered `hooks.before` and `hooks.after` reference arrays from defaults then backend. No references means no traffic. Reject duplicate effective stage references and attempts to remove inherited checks. There are no mandatory or disable flags. Each configured decision must succeed to proceed. Preserve the M15d payload, safe errors and denial behavior on every exchange.
- Support independent hook authentication inline or via profiles using only `headers` or `clientCredentials` when configured. Apply guarded destinations, separate credential and token lifecycles, bounded waits and no retries. Never send caller, relay or backend credentials to a hook. Show actual data disclosure and trust requirements.
- Allow noncolliding fixed headers on interactive and client credentials OAuth requests to the bound MCP endpoint. Support omitted backend `auth` for deliberately unauthenticated upstreams only. Portal authentication and authorization stay mandatory. Fail closed on configuration, secret or acquisition errors.
- Update examples and procedures for shared changes, rotation, hook order, failures and publication. Preserve compatible backend grants on hook-only edits while renewing affected consent and retiring obsolete pending work and continuations.

**Required tests.**

- Repeat the recurring M15e checks. Cover neither, either and both stages, inherited and local arrays, shared references and profiles, duplicate or unknown hooks, invalid flags, disallowed auth modes, header collisions and unavailable credentials. Compare effective order with captured traffic.
- Repeat the [M15d matrix](#m15d--optional-http-hooks-for-tool-calls) across versions and replicas with multiple decisions. Fail each position, including on continuations. Check order, short-circuiting, dispatch counts, cumulative limits, expiry and cancellation after waits, suppressed output and no retry. Repeat M15g acquisition, rotation and outage checks for hook credentials and shared profiles. Verify exact destinations and redaction.
- Exercise authenticated portal access to an unauthenticated upstream, both OAuth modes with fixed additions and independent hook credentials. Capture negotiation, listing and call traffic. Require no fallback after errors, no ambient credentials and no additional headers reaching issuer or other endpoints. Publish a shared hook change on populated fixtures and verify selective retirement and rollback.

## M15i — Offline authoring tools and validated configuration recipes

**Scope.** After M15h review, complete the [operator and AI authoring experience](SPEC.md#configuration-authoring) and exhaustive example catalog for the delivered version 1 contract.

**Acceptance criteria.**

- Support offline `--validate`, `--explain portal <id>`, `--explain backend <id>`, stable `--json` results and `--schema <kind>`. Share startup semantics, report independent errors with file and field paths, conflicting references and suggestions, and explain provenance and effective access. Clearly separate static conclusions from runtime dependencies. Preserve validation exit status, warnings, publication and callback information. Keep all output redacted.
- Ship rich offline JSON Schemas by kind with descriptions, completion and diagnostics for valid alternatives, defaults, inheritance, units, limits and security implications. Associate locally in Rider and VS Code outside application JSON. Document copied and external workspaces.
- Provide task-oriented `config/README.md`, scoped `config/AGENTS.md`, `config/examples/README.md` and machine-readable `config/examples/index.json`. Index each supported field, setting, mode and alternative with paths, assembly instructions, commands, synthetic inputs and expected effects. Include omissions, built-ins, shared defaults, overrides, interactions, mutually exclusive choices and isolated invalid recipes with expected errors. Keep live prerequisites separate.
- Include minimal, direct, interactive and mixed examples, Engineering and Partners, Automation, Reports and Analytics, local Cloudflare, optional Atlassian and standalone provider variants. Cover host, deployment, telemetry, trust and secrets, aliases, policy combinations, registrations and returns, authentication profiles, headers, relay, application tokens, hook ordering, limits, continuation behavior, tool filters, fixed and selectable connections, creation caps, application names, lifetime, pruning, changes and rollback.
- Automate coverage and parity checks. Detect omitted settings, broken paths, examples that miss their advertised option, drift between help, schemas and runtime, stale expectations and accidental disclosure.

**Required tests.**

- Repeat the recurring M15e suite from a clean setup. Compare the machine and human indexes against shipped schemas, loader, host, scripts, Compose and OpenShift settings. Exercise coverage checks on deliberate omissions and stale entries. Discover every example, validate positive and negative outcomes, and compare assembled graphs with the actual CLI and observed effects.
- Check every schema export offline against shipped associations. Verify Rider and VS Code completion, alternatives and diagnostics for shipped, fresh and copied files. Follow both authoring guides, resolve all references locally and validate guide fragments in context.
- Exercise both explain targets and validation in text and JSON for success, warnings and several independent errors, including unresolved auth, forbidden overrides and case-insensitive header collisions across files. Compare deterministic paths, remedies, sources, defaults, authorities, callbacks, mappings, filters, auth, hooks and budgets with startup. Verify read-only behavior without a database or providers and scan success and failure output for seeded secrets.
- Run the shared examples against controlled services. Check Engineering and Partners access, callback changes and separate consent. Verify the distinct Automation caller and reporting identity, Analytics-only scope and header edits and inherited plus local hook decisions on continuations. Compare explanations with actual allowed and denied tools and credential destinations.

## M16 — Illustrated README, operator runbook and source documentation

**Scope.** After [M15i](#m15i--offline-authoring-tools-and-validated-configuration-recipes) review, use the [current names](SPEC.md#local-names-and-cutover) throughout the text, code examples and visuals. Deliver the [root README and RUNBOOK](SPEC.md#readme-and-operator-runbook), rendered infographics and maintainable sources. Reconcile linked client, deployment and operational guidance with the final product. Complete [source documentation](SPEC.md#source-documentation) across MCPGateway’s production code using `code-quality` and existing project conventions.

**Acceptance criteria.**

- The README gives a working quick start, explains the finished browser journey and links to setup, compatibility evidence and limitations. Accessible infographics render in the repository with legible labels, directional arrows, trust boundaries and text equivalents. Readers can trace direct and interactive identities, shared return routing, fixed and user-selected connections, scoped consent and removal, credentials, tool discovery, dispatch and continuations, session and grant storage, expiry, refresh, revocation and telemetry boundaries.
- `RUNBOOK.md` takes an operator through Docker Compose, private local HTTPS and OpenShift with Vault, ExternalSecret and mounted files. Include prerequisites, the local auth host and production callback configuration, issuer-specific exceptions, mapping IDs, eligibility and creation policy, shared limits and reservations, switching versus replacement, registration changes, onboarding, offline reconnect migration, probes, functional checks, rollout, rollback, rotation, monitoring, troubleshooting, retention, cleanup preview, portal and backend removal, offline detach, safe restore and teardown. Identify expected outcomes and actions for common failures.
- Cover every supported setting and override, including CLI, environment, Compose, scripts, telemetry, deployment paths and all JSON fields. State consumers, types, defaults, required conditions, units, limits, precedence, inheritance, restart behavior and handling of secrets. Link the M15i example index and authoring guide from both guides, reuse the verified examples and distinguish live prerequisites from controlled checks.
- Show [backend application tokens](SPEC.md#oauth-client-credentials-for-backends) separately from portal credentials and named connections. Explain shared application authority, scope selection, secret sources, token lifetime, rotation and failure handling.
- Show automatic registration, public client metadata and dynamic registration, opt-out, explicit consent and cleanup. Trace shared profiles, ordered hook decisions and independent hook credentials, OAuth plus fixed headers and intentionally unauthenticated upstreams.
- Show [optional tool call hooks](SPEC.md#http-hooks-for-tool-calls) in the diagrams and runbook. Explain the default, data shared with each trusted endpoint, decisions on continuations and the risk of repeating a completed action after a blocked response.
- Explain optional direct application names, verified GUIDs and fallback, when requests appear and how **Review access** differs from granting access.
- Document [redeployment outcomes](SPEC.md#configuration-changes-across-deployments) with before and after examples. Explain restart versus offline publication, how to check retained and retired access, when clients must relist, approve or reconnect, and how to recover a rejected or interrupted change.
- Public API documentation tells callers what inputs are valid, what results or failures to expect and which side effects and constraints matter. Comments beside non-obvious decisions explain the invariants they protect, including callback ownership, rejection of stale refresh results after disconnect and the distinction between protocol continuations and transport retries. Documentation changes preserve runtime behavior.

**Required tests.**

- Compare the reference with the M15i example index, final schemas, loader, host, scripts, image, Compose files and OpenShift manifests. Verify the runbook leads readers through [M11a](#m11a--json-schemas-and-configuration-examples) editor setup and example graph validation with `--validate`. Exercise defaults, inheritance, explicit overrides and precedence, including independent config and secret directories. Verify invalid settings fail as described. Follow the fixed and selectable examples through creation, cap enforcement, reuse, switching, renewed consent and retirement. Compare the walkthrough with the documented interactions.
- Follow the direct application guide with a named and an unknown client on a mixed portal. Verify the visible GUIDs and separate consent steps against the walkthrough. Check the documented absence of requests on an OAuth-enabled portal with only header mappings.
- Follow the runbook on a populated example through a label edit, OAuth mapping addition, removal and rollback. Compare the documented checks and expected access, preserved state and cleanup with the M15c results.
- Check the M15f setup and opt-out with known and automatically registered clients. Follow M15i validation, explanation and schema instructions. Compare effective settings with diagrams and runtime behavior, including the M15h combined and unauthenticated modes.
- Follow the M15g examples with a controlled issuer and backend. Verify application identity and tool restrictions for workload and delegated callers, then follow the rotation and outage procedures without replaying a call.
- Follow the runbook with controlled hook endpoints. Compare the disabled, allowed, denied and unavailable cases with actual traffic, client errors and tool effects for each stage. Verify the guidance never relies on replaying an action.
- Follow the documented clean Docker and local HTTPS procedures in isolation with synthetic credentials. Verify both local HTTPS names, readiness, discovery, authorization, cross-portal approval and removal, a permitted call, teardown and troubleshooting. Render and validate OpenShift resources and trace the Vault-to-file mappings against the tested mounts. Repeat the cleanup preview and offline detach with disposable records. Check recovery and rollout steps against M13 evidence. Report live checks separately.
- Render the README and runbook, regenerate the diagrams from source and compare them with the committed visuals and actual request and storage flows. Check readability, text equivalents, links, anchors, commands and asset paths. Repeat the M15a name audit on the final guides, diagram sources, rendered graphics and walkthrough. Scan examples, graphics, source files and captured output for secrets and private data.
- Inspect the host, each library, browser code and operator scripts for missing or stale contracts and explanations. Compare public API documentation with implementations and call sites. Trace callback binding, competing refresh and disconnect, and continuation and failure handling against the relevant tests. Check the source diff for unintended behavior changes.

# REVIEW — open and resolved findings

> **Open findings** None.
> The 62 resolved findings remain under [D040](DECISIONS.md), including [R58](#m11f--browser-transaction-isolation), closed as an accepted limitation, and [R90](#m15e--version-1-configuration-core), closed by user scope decision.

**Review scope:** M10 through `e488e4d`, M11 through `65d9786`, M11a through `a25c1a6`, M11b through `f70e0ba`, M11c through `390348e`, M11d through `a3524f7`, M11d1 through `72e8e7f`, M11e through `7463296`, M11f through `a7bd022`, M11g through `45f68be`, M12 through `3326617`, M13 through `6776494`, M14 through `46c8679`, M15 through `4dcf9a0`, M15a through `5154be3`, M15b through `07464e8`, M15b.1 through `54680ca`, M15c through `8d63e03`, M15d through `8711cea`, M15e through `707a0e5`
**Reviewer:** Codex
**Date:** 2026-12-23

## M10 — Refresh and recovery

### R33 — Conflicting refresh responses permit unsafe reuse

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:283–294,381–397`
- **Problem:** A 403 or 429 with new credentials or `invalid_grant` allowed reuse of the original refresh token.
- **Resolution:** Verified that all four cases now require recovery after one refresh POST, with no MCP dispatch. Clear transient rejections preserve the grant.
- **Status:** resolved

### R34 — A timeout before connection could delete a healthy grant

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:296–339`, `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:156–179`
- **Problem:** A connection timeout left a marked lease before the transport received a stream. The next replica deleted a healthy grant with four seconds of usable access remaining.
- **Resolution:** Verified that both one-second and two-second operation timeouts preserved the approval, version and deadlines. The first request sent no credential and ran no tool. On later demand the other replica refreshed once and ran the tool once. Lost replies and post-write timeouts retained the fence against reuse.
- **Status:** resolved

### R35 — A stale owner misses a successful takeover

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:112–152`
- **Problem:** A former owner requested reconnection after another replica renewed the same approved generation.
- **Resolution:** Verified the former owner rereads the winner, including during an ongoing takeover. Both callers used the renewed bearer after one refresh POST, with one dispatch each.
- **Status:** resolved

### R36 — Connection setup could outlast the refresh deadline

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:277–284,352–370`
- **Problem:** The form writer released the token when socket setup crossed the storage or absolute deadline. The provider received the credential even though the portal rejected the result.
- **Resolution:** Verified that the writer withheld the form at and after expiry of the storage TTL, session, caller authority or lease. Disconnect during setup also prevented submission. Both in-time controls sent one refresh form and ran the tool once. See [D038 and D039](DECISIONS.md).
- **Status:** resolved

## M11 — Sequential connections and logout

### R37 — An earlier reconnect can undo withdrawal for one client

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:274–279`, `src/Libraries/MCPKoskino.OAuth/InteractionStore.cs:31–58`, `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:30–34,142–150`
- **Problem:** A replacement already in progress could restore a withdrawn client's access and remove other clients' approvals.
- **Resolution:** Verified [D041](DECISIONS.md) with direct and proxy clients on two replicas. Old forms and a delayed replacement failed after withdrawal. The withdrawn client lost its tools and could not dispatch until fresh consent. The shared grant, another client's access and its pending login survived. The [connection guide](docs/interactive.md#connect-backends) explains this behavior.
- **Status:** resolved

### R38 — Expired or superseded wizard steps can leave a blank page

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:205–217`, `src/Libraries/MCPKoskino.OAuth/ConnectionsPage.cs:182–191`
- **Problem:** Returning after a provider step expired or choosing Keep after another tab replaced the grant could produce an empty HTTP 400.
- **Resolution:** Both cases returned restart guidance with HTTP 400, no-store and no-referrer across replicas. No client code or provider data appeared and the current grant remained intact.
- **Status:** resolved

### R39 — Failed provider returns still appear as pending connections

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:336–392`, `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:85–95,134–140`
- **Problem:** A rejected callback could leave an unusable login receipt visible as a pending connection until expiry.
- **Resolution:** Verified six rejection cases on two replicas. Each retired its own receipt and rejected replay without a provider exchange. Management showed only live attempts and preserved existing grants and approvals.
- **Status:** resolved

## M11a — JSON Schemas and configuration examples

### R40 — A definition named defaults.json selects two schemas

- **Severity:** minor
- **Where:** `.vscode/settings.json:3–12`, `tests/schema/editor.test.mjs:73–106`, `tests/schema/loader.test.mjs:63–67`
- **Problem:** The defaults association also matched backend, policy and portal definitions with ID `defaults`. The editor rejected their required `id` and suggested `trustedProxies`.
- **Resolution:** Verified in the checkout and a copied workspace that the graph root and all three definition paths each select just their own schema. Completion and diagnostics follow each kind. The startup loader accepted all three definitions together.
- **Status:** resolved

### R41 — Completion offers fields forbidden by the selected option

- **Severity:** minor
- **Where:** `config/schema.json:107–159,216–255,303–343`, `tests/schema/editor.test.mjs:108–162`
- **Problem:** Completion suggested literal values for sensitive headers, credentials incompatible with the selected OAuth registration and delegated scopes for application policies.
- **Resolution:** Verified that completion follows the selected header, registration and caller kind in both workspaces. Public literals, mounted secret references and delegated scopes remain available where permitted. The editor and draft 2020-12 validator agreed on 68 additional valid and invalid combinations.
- **Status:** resolved

## M11b — Portal mappings and tool policy

### R46 — Rolling back the assignment list revives rejected browser actions and cursors

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Grants/MappingRevisions.cs:25–32,59–70`, `src/Libraries/MCPKoskino.OAuth/InteractionStore.cs:106–111,127–145`, `src/Libraries/MCPKoskino.Gateway/CatalogPage.cs:27–40`
- **Problem:** Adding a second assignment and then removing it restored the previous portal digest. A rejected callback could approve a grant and a previously invalid cursor could return another page.
- **Resolution:** Verified that [separate portal revisions](docs/grant-storage.md#mapping-changes) keep old callbacks, forms, direct requests and cursors invalid after rollback. The original callback returned 400 with no exchange or grant, and paging sent no backend requests. Tests covered additions, removals, reordering and empty lists. Equivalent shorthand preserved the pending login, which completed exactly once.
- **Status:** resolved

### R47 — Management shows a pending login that the portal already rejects

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:34–38,138–144`, `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:147–155`
- **Problem:** After adding a second assignment during a first login to `search`, the portal rejected the original callback but still showed a pending login for that disconnected backend.
- **Resolution:** Verified that login lookup and status use the current portal revision. After a sibling change, both `InspectAsync` and management immediately excluded the obsolete login. A fresh login appeared and completed once across replicas. Existing approvals on unchanged assignments and pending logins on another portal survived.
- **Status:** resolved

## M11c — Common Entra return and browser handoff

### R48 — Reenabling interactive login revives old Entra returns

- **Severity:** major
- **Where:** `scripts/detach-interactive.sql:1–16`, `src/Libraries/MCPKoskino.OAuth/InteractionStore.Returns.cs:57–67`, `docs/grant-storage.md:61–86`
- **Problem:** An empty assignment list left the original portal revisions intact. Restoring interactive login on the same primary revived a pending Entra callback and receipt.
- **Resolution:** Verified the [offline cutover](docs/grant-storage.md#disable-the-last-interactive-portal). The script refused live assignments and ran twice safely after drain. Direct-only startup worked without the database mount. After reattachment, unexpired setup, confirmation, challenge, callback and receipt handles all returned 400 with no exchange. A fresh login completed once across two replicas and an existing reference still worked.
- **Status:** resolved

### R49 — The upgrade check can accept a single-name server certificate

- **Severity:** minor
- **Where:** `scripts/local_https.py:50–79,198–208,235–249`, `compose.https.yaml:8–9,37–38`, `docs/local-https.md:19–42`
- **Problem:** A two-name `portal.crt` passed the upgrade check while Kestrel's older `portal.pfx` lacked the callback hostname.
- **Resolution:** Verified both hostnames against the matching bundle. Validation, launch and simulated trust installation rejected mismatched single-name and dual-name bundles before making changes. The certificate check rejected a malformed PFX and scoped removal still worked for the old installation.
- **Status:** resolved

## M11d — Shared backend returns and registration binding

### R50 — Malformed provider metadata can retire valid grants

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:128–142,169–170,337–342`, `src/Libraries/MCPKoskino.Grants/PostgresRegistrations.cs:42–57`, `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:173–178`
- **Problem:** Discovery compared the raw `revocation_endpoint` text before validating the URL. A temporary provider error could cause refresh to delete a valid grant or a new connection to replace the shared registration.
- **Resolution:** Verified [D062](DECISIONS.md) on two replicas. Empty, foreign and query-bearing revocation URLs stopped connection and refresh before submission. The registration, grant version and approval survived. Restoring the original metadata allowed one refresh with the existing client. A valid endpoint change still required reconnection. The [recovery guide](docs/interactive.md#refresh-and-recovery) covers both outcomes.
- **Status:** resolved

## M11d1 — Rename the application to MCPGateway

### R51 — Losing a project ID can select a new database with overridden secrets

- **Severity:** major
- **Where:** `scripts/local_https.py:127–136,205–213,251–255`, `tests/https/profile_test.py:123–136`
- **Problem:** The missing-ID guard looks only under `DEPLOYMENT/secrets`. In an existing temporary legacy home with `SECRET_DIR` pointing to `server-files`, removing just the project file let `prepare`, `validate` and `up --deployment` each write a new ID under either variable prefix. A Docker stub observed startup targeting a new project, which would leave the original PostgreSQL volume behind. The default directory stopped safely.
- **Resolution:** Verified [D068](DECISIONS.md) with both prefixes. A missing ID and existing database files stopped preparation, validation and startup before writes or Docker calls. Restoring the ID retained the SQL row and volume. The documented `new-project` command created an intentional trial once and left shared mounts unchanged.
- **Status:** resolved

### R52 — An existing direct stack with an override file goes undetected

- **Severity:** major
- **Where:** `scripts/compose.py:14–31,42–45`, `docs/rename.md:85–102`
- **Problem:** On Colima, starting the M11d PostgreSQL service in an unrelated folder with a standard `compose.override.yaml` recorded both files in `ConfigFiles`. The launcher ignored this comma-separated entry, silently selecting the empty default project both before and after a folder move. A subsequent startup could create a second database. Explicit project selection retained the original row and volume.
- **Resolution:** Verified on Colima that the launcher requires explicit selection for the override stack both before and after a folder move. The selected project loaded the standard override and retained its row and volume. A single-file stack was adopted in place. The two HTTPS layouts remained separate.
- **Status:** resolved

### R53 — Explicit private paths can bypass the project collision check

- **Severity:** major
- **Where:** `scripts/local_profile.py:30–49`, `scripts/local_https.py:139–149,218–222`
- **Problem:** With both roots present, setting `LOCAL_DIR` and `TLS_DIR` to the new installation allows private operations but leaves the controlled comparison path in the old home. For identical private and controlled project IDs in the selected new home, a Docker stub received `down --volumes` for their shared project. Selecting the same installation via `HOME_DIR` correctly refused. The private command could discard the controlled database.
- **Resolution:** With both roots present, each variable prefix and both explicit selection methods rejected colliding IDs before a Docker call or change to either profile or tunnel. Distinct IDs permitted teardown of only the selected private project.
- **Status:** resolved

### R54 — The validation example can check the wrong Compose project

- **Severity:** minor
- **Where:** `docs/configuration.md:78–83`, `docs/rename.md:95–100`
- **Problem:** The validation example uses raw `docker compose exec`. For an M11d project reused automatically by the launcher, raw Compose selected `mcp-gateway` and `ps` missed the original running PostgreSQL service. The same selection for `exec` can fail or validate an unrelated deployment.
- **Resolution:** The [validation example](docs/configuration.md#validate-a-deployment) now uses the startup launcher. Verified the project and host command for both fresh and automatically adopted stacks. Colima evidence also confirmed validation after explicit selection with an override.
- **Status:** resolved

## M11e — Named connections and portal permissions

### R55 — A stale confirmation removes access the owner never saw

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.OAuth/BackendWizard.cs:159–165,205–208,311–329,431–442`, `src/Libraries/MCPGateway.Grants/PostgresGrant.cs:114–135,176–188,310–316`
- **Problem:** The form binds the grant generation and the initiating client's approval flag. Approving another client leaves both unchanged. In two-replica checks an old management page listed only the original proxy client. After a direct client gained access, Remove portal access returned 200 and removed both. Global disconnect similarly removed a newly approved west client absent from the page. A replacement also erased a west approval added during the provider step. Declining the replacement preserved it.
- **Resolution:** Verified [D071](DECISIONS.md) on two replicas. Old portal removal, global disconnect and replacement requests returned 400 and preserved new approvals, including a different portal's approval granted during the provider step. Fresh confirmation worked. New pending work for the selected client blocked an old withdrawal. Other clients' pending work and approvals survived withdrawal and did not block it.
- **Status:** resolved

### R56 — Pending sign-ins omit the affected client identity

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Grants/PostgresGrant.cs:25,149–164`, `src/Libraries/MCPGateway.Core/ConnectionStatus.cs:7`, `src/Libraries/MCPGateway.OAuth/BackendWizard.cs:156–165`
- **Problem:** Inspection reduces all pending logins on a portal to one flag. With a first login for `oauth:cli` waiting at the provider, management on the second replica offered global disconnect and showed “no approved clients. Sign-in pending.” The verified client was absent. The owner cannot tell whose attempt a removal or replacement will cancel under [D069](DECISIONS.md).
- **Resolution:** Verified that the first pending login now shows `oauth:cli`. Management and wizard views distinguished direct and proxy clients with matching IDs across portals and separated pending replacements from approvals. Cancelled, expired and superseded attempts disappeared. The [impact tests](tests/MCPGateway.Portal.Host.Tests/OAuthTests.Impact.cs) also checked protected storage and telemetry.
- **Status:** resolved

### R57 — Operator guidance conflicts with the named connection cutover and removal scopes

- **Severity:** minor
- **Where:** `docs/grant-storage.md:116–124`, `docs/configuration.md:340–341`, `docs/telemetry.md:62–63`
- **Problem:** The mapping guide still promises retained grants when upgrading from client-only permissions and suggests rollback to a mapping-aware host. The named migration retires those grants and requires a compatible binary. The catalog guide directs operators to create separate backend files for two accounts. The telemetry table describes only single-client withdrawal, although portal removal also emits `Withdraw`, and suggests a disconnect affects the entire backend.
- **Resolution:** Checked the [cutover and rollback guidance](docs/grant-storage.md#named-connection-cutover) against the migration and subsequent mapping changes. The [catalog guide](docs/configuration.md#catalog-limits-and-paging) explains the two-account example and independent definitions. The [telemetry guide](docs/telemetry.md) now matches both withdrawal scopes and global disconnect for one named connection.
- **Status:** resolved

## M11f — Browser transaction isolation

### R58 — Shared Entra return redirects to the wizard after caller expiry

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.OAuth/InteractionStore.Returns.cs:36–61`, `src/Libraries/MCPGateway.OAuth/ProviderHandoff.cs:74–83,210–215`, [final-write rule](SPEC.md#concurrent-browser-operations).
- **Problem:** If caller access expires during the authenticated shared Entra resume insert, PostgreSQL can store an expired protected handoff. The sign-in host still redirects to `/entra/resume`. The user sees HTTP 400 and must [restart sign-in](docs/interactive.md#expired-entra-handoff).
- **Resolution:** Closed as a user-accepted limitation under [B007](DECISIONS.md). The behavior remains unchanged. In a paired two-replica check with an existing session and approved grant, releasing the insert one second before expiry opened the wizard once. One second after expiry the stored deadline still matched the caller's expiry. Both replicas rejected the redirect before the wizard opened. The late return created no authorization, code, token, session, backend login, grant or approval. Existing records were unchanged and the approved tool remained available on both replicas. Each callback exchanged once and replay returned 400. All 16 original deadline cases and six shared backend cases passed. Expired backend writes still roll back without redirecting.
- **Status:** resolved

### R59 — A timed-out callback still appears as a pending sign-in

- **Severity:** minor
- **Where:** `src/Libraries/MCPGateway.OAuth/BackendWizard.cs:489–547`, `src/Libraries/MCPGateway.Grants/PostgresGrant.cs:107–133`, `tests/MCPGateway.Portal.Host.Tests/OAuthTests.BrowserDeadlines.cs:178–209`
- **Problem:** After a successful provider exchange, locking the existing `connection:` cutoff row through the command timeout caused HTTP 503. The prior grant survived and replay returned 400. Even after releasing the lock, one claimed login remained in `backend_auth.logins` and Connections on the other replica still counted it in the removal impact. The browser has no usable return for this attempt.
- **Resolution:** Verified that rollback precedes cleanup of the exact claim with a separate one-second budget. After a cutoff timeout only the independent attempt remained in PostgreSQL and on the other replica's Connections page. It accepted a decline. The original approval and grant version survived, and replay returned 400 without repeating the exchange.
- **Status:** resolved

## M11g — Database cleanup after redeployment and expiry

### R60 — Database recovery leaves ready hosts outside the publication lock

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Grants/DeploymentGuard.cs:18–120`, `src/Libraries/MCPGateway.OAuth/OAuthProxy.cs:178–184`, `tests/MCPGateway.Portal.Host.Tests/OAuthTests.Cleanup.cs:86–150`
- **Problem:** After losing their dedicated sessions, both replicas previously reported ready while offline maintenance could acquire the exclusive publication lock.
- **Resolution:** Verified that both stores check the shared lock and accepted deployment before resuming database work. After a database outage and after loss of only the lock sessions, requests and readiness restored protection. Maintenance remained excluded until both replicas drained. When maintenance acquired the lock first, references and readiness returned 503 while direct access worked. Pending and superseded deployments also returned 503. A current host served the preserved reference.
- **Status:** resolved

### R61 — Delayed discovery recreates a retired provider registration

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Grants/PostgresRegistrations.cs:34–79`, `tests/MCPGateway.Portal.Host.Tests/OAuthTests.Cleanup.cs:405–475`
- **Problem:** Discovery delayed across publication could register with a retired endpoint and insert obsolete state after cleanup.
- **Resolution:** Verified deployment checks in separate transactions for acquisition and completion. Publication succeeded during the provider call. With the old host stopped or disconnected, delayed metadata triggered zero registration requests and a response to an earlier request left no obsolete row. A surviving claim rejected late completion. After its timeout the current host registered once and reused that result.
- **Status:** resolved

### R62 — Cleanup duplicates the persisted client identity format

- **Severity:** minor
- **Where:** `src/Libraries/MCPGateway.Core/CallerContext.cs:25–35`, `src/Libraries/MCPGateway.Grants/MappingRevisions.cs:34–35,149–151`, `tests/MCPGateway.Portal.Host.Tests/OAuthTests.Cleanup.cs:203–228`
- **Problem:** Independent identity formatting in the retirement planner could diverge from the stored client keys and erase valid approvals.
- **Resolution:** Verified that consent and retirement share the existing key format and classification in `CallerContext`. Publication retained direct and proxied approvals with identical textual IDs. Removing and restoring the OAuth client removed only its approval. The direct approval remained valid.
- **Status:** resolved

## M12 — Replica resilience and capacity

### R42 — A stalled authentication dependency blocks unrelated reference requests

- **Severity:** major
- **Where:** `src/Hosts/MCPKoskino.Portal.Host/Admission.cs:25–32,56–78`, `src/Libraries/MCPKoskino.OAuth/OAuthEndpoints.cs:37–50,266–268`
- **Problem:** In controlled Kestrel checks, 32 sign-ins waiting on one client metadata endpoint occupied every interactive slot. A previously working reference list for a different, pre-registered client returned 429 while direct access still worked. Separately, 64 direct requests waiting on Entra configuration occupied every portal slot before the caller limit ran. References again received 429 despite healthy PostgreSQL and no need for either stalled dependency.
- **Resolution:** Verified [D050](DECISIONS.md) with separate and simultaneous stalls. Sixteen sign-ins and 32 direct validations remained in flight while reference access and readiness worked. Excess requests received 429 with retry guidance. New requests succeeded after release.
- **Status:** resolved

### R43 — Saturation turns an ineligible backend into a catalog failure

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolGateway.cs:86–88,154–168,194–199`
- **Problem:** Backend admission reports overload and marks the portal degraded before checking credential eligibility. With a single relay backend a caller lacking the required header received an empty list. While two other principals held 16 calls with valid relay headers, that same caller received 429. Workloads excluded from interactive backends also encounter the limiter first.
- **Resolution:** Verified that missing relay credentials, workloads on managed backends and unapproved clients retain their prior list and call results during saturation. Skipping these callers caused no degradation. Eligible callers received 429 with retry guidance or healthy partial results. A refused form handle could resume once after release.
- **Status:** resolved

### R44 — Early admission responses lose callback privacy protections

- **Severity:** major
- **Where:** `src/Hosts/MCPKoskino.Portal.Host/Program.cs:159–162`, `src/Hosts/MCPKoskino.Portal.Host/Admission.cs:46–67`, `src/Libraries/MCPKoskino.OAuth/OAuthEndpoints.cs:84–88`
- **Problem:** Admission returns before the OAuth middleware sets response headers. A backend callback carrying synthetic code and state returned neither `Cache-Control: no-store` nor `Referrer-Policy: no-referrer` when the portal refused it with 429 or 413. The shutdown response takes the same early path.
- **Resolution:** Verified both privacy headers on 429, 413 and drain refusals. The rate-limited response retained retry guidance. Refusals exposed no callback values and left the valid callback available for one exchange.
- **Status:** resolved

### R45 — Slow grant checks can occupy every reference slot

- **Severity:** major
- **Where:** `src/Hosts/MCPKoskino.Portal.Host/Admission.cs:83–98`, `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:261–270`, `src/Libraries/MCPKoskino.OAuth/OAuthEndpoints.cs:323–328`, `src/Libraries/MCPKoskino.OAuth/InteractionStore.cs:36–40`, `docs/capacity.md:45–51`
- **Problem:** [D052](DECISIONS.md) fixes the direct Keep and Connect stalls. It leaves `/finish` outside both browser limits. A Keep transaction holds the principal lock while waiting for a grant. Finish waits for that same lock during issuance. With four users' grant rows locked for one backend, four Keep actions and 16 managed calls left independent reference access working. Submitting three previously issued Finish forms per user added 12 confirmed PostgreSQL principal lock waits. This filled all 32 slots, exceeding the documented maximum of 28. A fifth user's reference discovery and fixed call returned 429 while direct fixed access and readiness succeeded. All work recovered after unlock. The same load with Finish forms for different users preserved reference access.
- **Resolution:** Verified [D075](DECISIONS.md) in `src/Hosts/MCPGateway.Portal.Host/Admission.cs`. With four Keep actions and 16 calls blocked, Finish proceeded for the same and different owners. Blocking issuance too admitted four of 12 forms and refused eight with 429, retry guidance and privacy headers. The refused forms worked once on the other replica. Both traffic orders, shared handoffs, sign-out, eligibility, partial lists, readiness and dispatch counts passed. A separate controlled check held 16 calls, four probes, four Keep actions and four Finish requests. Four independent reference calls still ran concurrently. A fifth received 429. The cross-portal gate test confirmed 12 spare slots per replica.
- **Status:** resolved

### R63 — The mixed load test overlaps sweeps and misses cleanup failures

- **Severity:** major
- **Where:** `tests/MCPGateway.Portal.Host.Tests/OAuthTests.Capacity.cs:158–160,205–210,250–254`, `tests/MCPGateway.Portal.Host.Tests/CapacityMeasurements.cs:39–55,122–140`, `docs/capacity.md:182–186,276–282`, `docs/capacity-sample.tsv`
- **Problem:** The 12-client mixed rotation phase starts six parallel sweeps on only two workers. Each production worker awaits its previous pass. In an isolated Linux Release run, three OAuth sweeps reported `Unavailable` and 150 of 450 expired tokens remained at the drain assertion. A repeat passed with one `Unavailable` sweep counted among 120 operations. The TSV records timeouts but misses these failures because a failed store sweep returns normally. This makes the cleanup rates, drain time and error claim unreliable. The separate fault and restore checks passed. This evidence concerns the benchmark and does not establish a production cleanup defect.
- **Resolution:** Verified [D076](DECISIONS.md) and reconciled the [published reports](docs/capacity.md#cleanup-during-load-and-recovery) with the five recorded runs. Three further isolated runs completed 90 of 90 normal visits per store, drained all 15 backlogs and detected both injected failures and the interruption each time. The capacity tests also passed in the full suite. In a separate controlled check all six grant visits failed during rotation. The report credited zero complete passes and counted all 114 foreground requests. Five separately reported passes then cleared all 450 continuations.
- **Status:** resolved

### R64 — The shared callback test counts cleanup waiters

- **Severity:** major
- **Where:** `tests/MCPGateway.Portal.Host.Tests/OAuthTests.AdmissionHandoff.cs:17–30` and `OAuthTests.AdmissionGrants.cs:104–119`, introduced in M12 by `b879210` and `b57210e`.
- **Problem:** `AdmissionBoundsSharedRoutingBeforePortalSelection` timed out in the full Linux suite before checking refusal or reuse. All 22 admission cases passed in isolation. The test locks `Interactions` and waits for exactly eight blocked sessions across the database. A controlled overlap with a real cleanup pass showed eight waiting readers plus one cleanup waiter. The helper timed out even though the next callback received 429 and the original handle worked once on the other replica. This makes the test unreliable. The observed admission behavior was correct.
- **Resolution:** The test now waits for eight distinct readers on `Interactions` in the fixture database and a separate cleanup lock request. The independent Linux Release rerun passed with real cleanup blocked. The ninth callback received 429 within two seconds with retry and privacy headers, without an exchange. After release the other replica accepted the handle once, and replay failed. Under [B009](DECISIONS.md) only this test was rerun.
- **Status:** resolved

## M13 — Docker and OpenShift delivery

### R65 — Live Compose lacks a tunnel procedure that preserves release and rotation settings

- **Severity:** minor
- **Where:** `docs/deployment.md:72–95`, `docs/local-https.md:219–247`, `scripts/local_https.py:166–175,202–229`
- **Problem:** The original tunnel instructions led to `up --deployment`, which replaced the pinned image with a source build and omitted both previous PFX mounts. The launcher's `down --deployment` also discarded the database.
- **Resolution:** Verified the [direct tunnel procedure](docs/deployment.md#reach-the-running-release-on-colima) on two disposable Colima replicas. Both retained the locally pinned image and read-only previous certificate mounts. Each served both HTTPS names and passed 12 concurrent requests. Closing each tunnel left no listener. Both portal containers, PostgreSQL, the key count and a test row survived tunnel closure and a subsequent Compose stop and start.
- **Status:** resolved

## M14 — Client and operator acceptance

### R66 — Local setup still reports the shared Entra return as unverified

- **Severity:** minor
- **Where:** `docs/local-https.md:6–10`, `DECISIONS.md` D055
- **Problem:** The setup guide and D055 still described live verification as outstanding after the supervised trial succeeded.
- **Resolution:** Checked both links and the exact Web redirect against B010 and the [supervised trial](docs/cloudflare.md#supervised-verification-on-2026-12-20). The local guide now distinguishes the synthetic test from the verified live sign-in, client return and authenticated list.
- **Status:** resolved

### R67 — Storage verification still uses the retired browser exclusions

- **Severity:** minor
- **Where:** `docs/grant-storage.md:442–449,458–464`, `README.md:177–190`
- **Problem:** The storage guide referenced a retired Bash array. Reusing it excluded the stalled connection and four shared registration cases from the grant check.
- **Resolution:** Matched the five [standalone commands](docs/grant-storage.md#verification) to the fresh-shell runs and the independent unfiltered suite. Grant, cleanup, refresh, isolation and deadline checks passed 57, 18, 66, 23 and 23 cases respectively. The grant check included all five affected cases and the isolation check included the stall. The README runs all 555 tests without filters.
- **Status:** resolved

## M15 — Animated portal controls and interaction feedback

### R68 — A delayed result shows the previous account’s dashboard

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.OAuth/ConnectionsPage.cs:187–209`, `BackendWizard.cs:61–76`, `InteractionStore.cs:170–180`
- **Problem:** Rechecking the original POST’s cookie cannot detect an intervening account switch. In two tabs sharing a browser across two replicas, A disconnected and provider revocation paused. A direct application requested access for A during the pause. The second tab signed in as B and showed no requests. After revocation returned, the first tab displayed A’s client identity, newly requested application and selection form. These data were absent from the original page.
- **Resolution:** Verified the shared browser marker through publication across two replicas. A switch during provider revocation returned a standalone result without A’s details or forms. Removal persisted with one provider call. Same-account tabs and independent browsers retained the authorized dashboard. Loss of authority during publication rolled back the new forms.
- **Status:** resolved

### R69 — The deleted grant’s deadline can suppress an authorized dashboard

- **Severity:** minor
- **Where:** `src/Libraries/MCPGateway.OAuth/InteractionStore.cs:38–58,170–180`, `ConnectionsPage.cs:187–209`
- **Problem:** The request-scoped `commitBefore` carries a completed removal’s grant deadline into the separate transaction that publishes the dashboard. With a five-minute storage TTL, disconnect at 298 seconds returned a dashboard on immediate provider acceptance. Four seconds of simulated provider latency yielded only the standalone result, omitting the affected connection and clients. Both disconnects committed, the ten-minute management visit was still valid and the database was healthy.
- **Resolution:** Verified transaction-specific deadlines. After four seconds of simulated provider latency the authorized dashboard showed the completed disconnect and provider outcome past the former grant expiry. Replay failed. The original visit and caller deadlines still constrain publication.
- **Status:** resolved

### R70 — The empty dashboard sends users back to a consumed return

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.OAuth/ConnectionsPage.cs:145–146`, [portal checks](docs/portal.md#repeat-the-browser-checks)
- **Problem:** “List tools in your app, then refresh” leads to a failed sign-in return. After a successful direct list, refreshing the dashboard returned HTTP 400 and zero choices on both `/signin-entra/<portal>` and `/entra/resume`. A fresh visit to `/connections` returned HTTP 200 and one choice. Refreshing a result dashboard can also resubmit a consumed POST.
- **Resolution:** Verified that **reopen Connections** uses a fresh GET of `/connections`. Following the link by keyboard after both return paths and a management result revealed the application after listing. A consumed selection stayed absent until a new list. Checked the updated guidance and captures.
- **Status:** resolved

### R71 — First connection omits the effect on pending sign-ins

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.OAuth/ConnectionView.cs:63,221–239,263–295`, `docs/interactive.md` under Connect backends
- **Problem:** With no saved grant and attempts pending on two portals, the visible prompt says only that an attempt is pending and **Allow and connect** opens provider sign-in. The affected clients are inside collapsed **Manage connection**. Even there the wizard omits the effect of this primary choice. A successful first sign-in cancelled both outstanding attempts and the earlier return received HTTP 400.
- **Resolution:** Verified the visible warning, both affected portals and pending clients before **Allow and connect** in the running wizard and example 21b. Across replicas, **Skip** preserved both attempts. A successful first connection ended them and the earlier return failed. The guide describes both outcomes.
- **Status:** resolved

### R72 — Walkthrough transitions can show another provider and incorrect outcomes

- **Severity:** major
- **Where:** Local `portal-tour/journey.html:118–146,183–208,240–396`, [walkthrough checks](docs/portal.md#repeat-the-browser-checks)
- **Problem:** At both 1280 and 390 pixels, starting at 30, replacing, finishing, redeeming the code and confirming the direct application showed **Review search/default** alongside Cloudflare’s destination, scopes and tools. From 01, skipping twice and finishing said both grants were ready despite two disconnected cards. Disconnecting the pending-only attempt at 21 reported unavailable revocation despite having no credential to revoke. After a confirmed direct review, **Manage connections** still offered the consumed selection before a new listing.
- **Resolution:** Checked all 39 examples at 1280 and 390 pixels and replayed the affected paths at both widths. Direct review after replacement retained the search destination, tools, prefix and scopes. Skipping both connections showed zero saved. Pending-only disconnect reported no credential to revoke. Direct selection returned only after listing again and reopening Connections.
- **Status:** resolved

## M15a — Cloudflare portal and MCPGateway local names

### R73 — The documented binary rollback hides live sessions from sign-out

- **Severity:** major
- **Where:** [Rollback compatibility](docs/rename.md#rollback-compatibility), [rollback procedure](docs/local-https.md#revert-the-graph-without-downgrading-the-host), `tests/MCPGateway.Portal.Host.Tests/OAuthTests.SharedReturn.cs:187–299`
- **Problem:** The prior rollback instructions allowed release `93a95ff`. On two replicas of that release, a session on an unchanged origin remained usable with the new cookie prefix but disappeared from sign-out after fresh authentication.
- **Resolution:** Confirmed the pinned `b48bf8e` tree has the original address tools and identical host source and build inputs. After reverting the graph on PostgreSQL, either cookie generation allowed sign-out across replicas on the unchanged portal. The other session survived its peer's logout. Retired tokens and handoffs stayed invalid and fresh authorization worked.
- **Status:** resolved

### R74 — Private overrides check the wrong installation for conflicting folders

- **Severity:** major
- **Where:** `scripts/local_profile.py:30–52,85–104`, [installation selection](docs/rename.md#https-profiles), `tests/https/profile_test.py:275–309`
- **Problem:** With both default roots present, explicit private and TLS paths could select one installation while validation and drain checked the other's controlled folders.
- **Resolution:** Verified both root choices and override spellings with and without an explicit home. Conflicts in the selected installation stopped validation and drain without filesystem changes or Docker calls. In separate synthetic homes, preview and apply also stopped before Docker. A conflict confined to the other installation allowed all four operations to reach the stub.
- **Status:** resolved

### R75 — Cutover steps restart competing tunnels before verification

- **Severity:** major
- **Where:** `docs/local-https.md:185–315,339–408,457–473,619–643`, [local address verification](docs/rename.md#local-address-verification)
- **Problem:** The private publication steps started a tunnel before checking the primary. Later instructions started controlled on the same port and could select the wrong trust owner for a private-only installation.
- **Resolution:** Checked that publication ends at recheck and each primary is verified before startup. Replayed both retained layouts with synthetic profiles, an external TLS directory and stubbed tunnel and Compose commands. Controlled drains before private starts. Mac integration uses the moved fixture or the staged fixture for private-only use. Checked the Mac simulations and the recorded Colima rehearsals in both directions.
- **Status:** resolved

### R76 — The client guide attributes earlier live results to the current return

- **Severity:** minor
- **Where:** `docs/client-verification.md:126–130,163–180`, `docs/cloudflare.md:267–321`
- **Problem:** The client guide attributed the 2026-12-20 Python and CLI checks to the current return, although those checks used the former local addresses.
- **Resolution:** Verified the guide names the [2026-12-21 supervised Python trial](docs/cloudflare.md#supervised-verification-on-2026-12-21) for the new origins and identifies both CLI results as historical. The host, callback configuration and live probe are unchanged since that trial.
- **Status:** resolved

## M15b — User-managed named connections

Reviewed the implementation, tests, guides and local walkthrough through `07464e8`. The verification record in that revision of `MILESTONES.md` reports 598/598 tests and packaged HTTPS passing. This re-review used offline checks and did not repeat service or browser runs.

### R77 — Unrelated approvals wait on the same backend lock

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Grants/PostgresGrant.cs:464–479`, `PostgresGrant.Choices.cs:75–123`, [concurrent browser actions](docs/grant-storage.md#concurrent-browser-actions)
- **Problem:** A blocked approval held the owner's backend-wide quota lock, delaying approval of another selected name on a different portal.
- **Resolution:** Checked that only creation takes the quota lock, after the target is locked. A change of selection coordinates on its mapping. The [two-replica regression](tests/MCPGateway.Portal.Host.Tests/OAuthTests.Choices.cs#L13) requires the unrelated approval to complete before releasing the first. [Conflict tests](tests/MCPGateway.Portal.Host.Tests/GrantTests.Choices.cs) still require one winner.
- **Status:** resolved

### R78 — The populated fixed-connection upgrade lacks verification

- **Severity:** major
- **Where:** [Upgrade test](tests/MCPGateway.Portal.Host.Tests/OAuthTests.ChoiceUpgrade.cs), [upgrade procedure](docs/grant-storage.md#upgrade-for-user-managed-connections)
- **Problem:** No test covered upgrading a populated pre-M15b store or discovering an eligible grant after its last fixed assignment disappeared.
- **Resolution:** Compared the fixture with the `186c91e` record shape. The test starts from populated `Retention`, interrupts `UserChoices`, checks rollback and resumes on the same graph. It verifies implicit and explicit names, approvals, filters and deadlines, then requires fresh consent to reuse the detached name.
- **Status:** resolved

### R79 — The documented local upgrade stops before reaching the new migration

- **Severity:** major
- **Where:** [README](README.md#mcpgateway), [rollback preparation](docs/local-https.md#prepare-a-compatible-rollback), [storage upgrade](docs/grant-storage.md#upgrade-for-user-managed-connections)
- **Problem:** The earlier rollback comparison failed against current source. Operators had no documented route from former addresses to the new schema.
- **Resolution:** Ran the documented Git comparison. The host and build inputs match between `b48bf8e` and `186c91e`. The guide confines these pins to the address change on `Retention`, then uses the current host with the unchanged graph for `UserChoices` and prohibits downgrade.
- **Status:** resolved

### R80 — Walkthrough cancellation omits the completed change

- **Severity:** major
- **Where:** Local `portal-tour/journey.html` functions `display` and `namedStep`, [interactive examples](docs/portal.md#screen-inventory)
- **Problem:** Cancelling beta after switching or approving alpha omitted the completed decision from screen 12.
- **Resolution:** Exercised the walkthrough JavaScript with a mock DOM in desktop and mobile modes. Cancelling at 41 → 42 or 40 → 45 → 46 retains exactly one alpha result and no beta change. Cancelling before consent shows no result.
- **Status:** resolved

### R81 — The walkthrough omits management and switching to a new name

- **Severity:** minor
- **Where:** [Browser test](tests/MCPGateway.Portal.Host.Tests/OAuthTests.Choices.cs#L260), [screen inventory](docs/portal.md#screen-inventory), local `portal-tour`
- **Problem:** The gallery lacked the management view of selected and retained names and the separate confirmation for switching by creating a new name.
- **Resolution:** Inspected both widths of screens 48–53 and checked the walkthrough's switch and denial transitions. The browser test checks impact before sign-in, preservation on denial, fresh approval on success, unaffected access on the other portal and backend, and independent details for retained names.
- **Status:** resolved

## M15b.1 — Connection management UX simplification

The handoff at `ed79e79` reports 604/604 unfiltered Release tests. Checked the packaged HTTPS, build and schema results and inspected 62 capture pairs. At both widths offline Chrome exercised 74 dialog controls and 16 cases without scripts or assets. This review did not rerun the service suite.

### R82 — The walkthrough restores removed access when the application lists tools again

- **Severity:** major
- **Where:** Local `portal-tour/journey.html:430–471,493–496` (`namedStep`), [screen 48 walkthrough](docs/portal.md#repeat-the-browser-checks).
- **Problem:** At 1280 and 390 pixels, disconnecting `alpha/mynewone` on 48 cleared the selection. After **List tools in app**, **reopen Connections** and **Confirm selection**, the walkthrough started the original 40 scenario with the deleted name selected and its slot occupied. After **Remove portal access** instead, the next dialog on 45 again showed the withdrawn `oauth:cli` approval. Switching to `projectY` from 49 also left the guidance on 48 naming `mynewone`. This affects the simulation only.
- **Resolution:** Offline Chrome verified the [repeat visits](docs/portal.md#repeat-the-browser-checks) at 1280 and 390 pixels. Portal removal kept the name and slot without the withdrawn approval. Global disconnect cleared the selection and released the slot. The guidance and dialogs followed `projectY` from 49 through cancellation and management. After a fresh direct approval and disconnect, a second name used the freed slot. The other portal and backend retained their approvals throughout.
- **Status:** resolved

## M15c — Direct application names, access review and safe redeployment

Checked the reports for 614/614 Linux tests, packaged HTTPS, Compose redeployment, dependency, format, 10 schema and 21 synthetic HTTPS checks. Independently built the Release host, ran three editor tests, rendered the OpenShift resources and inspected 62 desktop/mobile screen pairs. Offline Chrome verified all gallery links and the affected journeys at 1280 and 390 pixels. This review did not rerun services or access live tenants.

### R83 — A fixed mapping can retain a grant for an excluded tenant

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Grants/MappingRevisions.cs:31–33,193–198`, `PostgresGrant.Retirement.cs:34–44`, [deployment tests](tests/MCPGateway.Portal.Host.Tests/OAuthTests.Redeployment.cs).
- **Problem:** New grants record their owner's tenant in `PostgresGrant.cs:160–164`. During publication, a fixed slot alone satisfies `Reachable`. Only selectable mappings check delegated tenants. If X drops tenant A's last eligible `Y/default` mapping and R keeps the same fixed slot solely for tenant B, publication retains A's grant too. Re-adding X can then offer A reuse with fresh consent when [reconnection is required](SPEC.md#configuration-changes-across-deployments).
- **Resolution:** Verified [D095](DECISIONS.md) in the publication logic, [storage guide](docs/grant-storage.md#publish-a-change) and two-tenant regression. Before the fix, preview counted zero retirements instead of one. Both cases now pass. Removing X retires A's grant unless west serves A as a delegated tenant. Restoring X requires reconnect or fresh consent respectively. B keeps its generation, deadlines, approval and working call. Unknown legacy tenants keep the conservative slot check.
- **Status:** resolved

### R84 — Display map validation accepts malformed IDs and a blank name

- **Severity:** minor
- **Where:** `src/Libraries/MCPGateway.Configuration/ConfigurationLoader.cs:121–131`, `config/schema.json:470–486,500–504`, `tests/schema/loader.test.mjs:242–261`.
- **Problem:** On an empty direct portal, the Release host's `--validate` accepted both `+1234567-aaaa-4aaa-8aaa-aaaaaaaaaaaa` and `0x111111-aaaa-4aaa-8aaa-aaaaaaaaaaaa` as keys. It also accepted a valid key with only `\uFEFF` as the display name. The offline schema rejected all three. The loader can attach a label to a normalized ID the operator did not write, or show an empty line above the ID.
- **Resolution:** The loader compares the key with the hyphenated GUID ignoring case and includes U+FEFF in its blank check. Independently ran 19 cases through the Release host, including 18 paired schema checks. Both reject all three examples. Uppercase GUIDs and omitted labels remain valid. The loader rejects case-variant duplicate keys.
- **Status:** resolved

### R85 — The shared replacement walkthrough drops the application name

- **Severity:** minor
- **Where:** Local `portal-tour/journey.html:335–369,423–427`, [screen 30 walkthrough](docs/portal.md#repeat-the-browser-checks).
- **Problem:** At 1280 and 390 pixels, starting at 30 and choosing **Allow and replace**, **Finish** and **Client redeems code** showed **Engineering desktop** above the full GUID in the application selector. **Review access** then showed the GUID alone for `search/default`. The summary after **Skip** also dropped the name. The simulated portal configuration had not changed.
- **Resolution:** Offline Chrome verified the same name and full GUID in the selector, decision and summary after the shared replacement at both widths. The 05 flow retained both through each decision, 40 and 45 showed only the unmapped GUID, and the empty portal offered no application review on 15 or 29.
- **Status:** resolved

## M15d — Optional HTTP hooks for tool calls

### R86 — The after hook receives nested MCP metadata

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Backends/ToolHooks.cs:37–56`, `tests/MCPGateway.Portal.Host.Tests/EntraTests.Hooks.cs:21–55`.
- **Problem:** With both negotiated versions, an in-memory Release `BackendClient` exchange sent a synthetic marker at `response.content[0].content[0]._meta` to the after service. The SDK accepted a `tool_result` containing a text block. The projection strips metadata only on top-level blocks and their direct resources. This contradicts the documented disclosure boundary.
- **Resolution:** The configured after path rejects sampling blocks before projecting tool output. Controlled HTTPS checks on both versions verified that nested `tool_result` produces only an error indication. Valid blocks and embedded resources reached the hook without protocol metadata. The tests preserved business fields named `_meta` in structured output and checked the allowed client content.
- **Status:** resolved

### R87 — A null content item skips the after decision

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Backends/ToolHooks.cs:28–52`, `src/Libraries/MCPGateway.Backends/BackendClient.cs:152–166`.
- **Problem:** For a complete correlated result with `content: [null]`, the SDK returned a decoded collection on both versions. The Release client threw `NullReferenceException` while building the after request, before recording the stage or its failure. The gateway withholds the result but skips the configured decision. Other correlated content decoding failures already produce a sanitized error indication.
- **Resolution:** The wire reader marks correlation before checking content. On both versions, null items and malformed blocks now produced one tool call and one sanitized after request. Allowing that error still failed the call. A veto produced `-32011` with no output or continuation. The stage recorded both decisions.
- **Status:** resolved

### R88 — The after hook loses the negotiated structured output distinction

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Backends/WireExchange.cs:116–145`, `src/Libraries/MCPGateway.Backends/BackendClient.cs:146–166`, `src/Libraries/MCPGateway.Backends/ToolHooks.cs:53–56`.
- **Problem:** The in-memory Release client sent a string `structuredContent` as a success on both protocols. On 2026-07-28 an explicit JSON null disappeared from the hook payload, making it indistinguishable from an omitted field. The pinned SDK documents the legacy object envelope in `ShouldWrapValueForLegacyWire` and permits any JSON value, including null, under SEP-2106 in `Tool.OutputSchema`. The two versions require different checks.
- **Resolution:** The after path checks the negotiated backend version and remembers field presence before SDK decoding. Captured requests distinguished omission from explicit null, preserved modern arrays and scalars, and preserved objects on both versions. Legacy non-object output produced only the error indication and failed the call. The extra validation applies only to configured after hooks.
- **Status:** resolved

### R89 — Telemetry checks omit form answer values and raw hook diagnostics

- **Severity:** minor
- **Where:** `tests/MCPGateway.Portal.Host.Tests/OAuthTests.Hooks.cs:37–52`, `tests/MCPGateway.Portal.Host.Tests/EntraTests.Hooks.cs:61–105,271–321`.
- **Problem:** The form test checks the prompt, handle and other markers in OTLP but never checks the answer value. The diagnostic body is used only in the refusal matrix without telemetry capture. The telemetry test covers a valid denial message. An accidental export of an answer alone or a malformed service diagnostic would pass these checks.
- **Resolution:** Repeated the successful and blocked resumed calls with separate answer and raw diagnostic markers. Only the intended backend request carried the answer. Neither marker appeared in hook requests, client replies, console logs or OTLP logs, traces and metrics. The malformed decision produced the generic `-32011` response and the `AfterHook` error signal.
- **Status:** resolved

## M15e — Version 1 configuration core

Review confirmed that R90 was the only finding left after the earlier whole-milestone review. I checked the removal in `8e6e5e8`, the current v1 tests and the updated guides. The verification handoff records two passing Linux Release runs (57/57 and 39/39), 14/14 schema and guide checks, format, dependency and artifact checks. [D109](DECISIONS.md) retains the applicable unfiltered and packaged checks recorded in `57221a0`.

### R90 — A formerly fixed grant can block an unchanged selectable prefix at cutover

- **Severity:** major
- **Where:** At `57221a0`, `src/Libraries/MCPGateway.Grants/PostgresGrant.Retirement.cs:20–52` and `src/Libraries/MCPGateway.Grants/PostgresGrant.Choices.cs:31–67`.
- **Problem:** The earlier upgrade reproduced a conflict between a formerly fixed `WORK` grant and a newer `work` choice. The old host at `4afe6db` listed both tools. Publication at `57221a0` skipped the legacy name hint, left both choices selected and blocked access to the unchanged choice.
- **Resolution:** The user excluded upgrades from the unreleased format and its published state under [D107 and D109](DECISIONS.md). The legacy migration failed and remains unsupported. The host now assumes a [fresh v1 installation](docs/configuration.md#first-installation-and-redeployment) with an empty database. I confirmed removal of the conversion and conflict resolution. The [v1 publication tests](tests/MCPGateway.Portal.Host.Tests/OAuthTests.Choices.cs) cover equivalent selections, original approvals and deadlines, and rejection of retired tool access after rollback. Independent schema migration checks remain in place.
- **Status:** resolved

### R91 — Selectable prefixes can collide when only letter case differs

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.Configuration/PortalDefinition.cs:17–30`, `src/Libraries/MCPGateway.Configuration/BackendDefinition.cs:31–37`, `src/Libraries/MCPGateway.Grants/PostgresGrant.Choices.cs:39–57,79–97`.
- **Problem:** With two selectable mappings on separate backends, I verified that both `issue` with name `work` and `WORK_issue` with name `default` pass `Eligible`. Their prefixes compare equal ignoring case. The fixed path rejects this pair. The selectable path parses the other prefix using exact case and skips the same backend entirely. Two mappings on one backend also check only the exact stored name. This misses the portal-wide uniqueness rule in D060.
- **Resolution:** Verified case-insensitive reservation of complete prefixes across backends and on concurrent selections of one backend. Publication and two-replica tests passed, including exact list and direct call dispatch.
- **Status:** resolved

### R92 — Consent shows the resource origin as the discovered issuer

- **Severity:** major
- **Where:** `src/Libraries/MCPGateway.OAuth/ConnectionView.cs:54–68`, `src/Libraries/MCPGateway.Configuration/AuthenticationReader.cs:34–38`, `src/Libraries/MCPGateway.Backends/BackendOAuth.cs:95–104`.
- **Problem:** When the issuer is omitted, the configuration contains only the permitted origin. The card always labels that value **Sign-in issuer**, even for a retained grant. The existing Cloudflare fixture discovers an issuer ending in `/tenant`. That distinct issuer never appears in the consent or management card.
- **Resolution:** Verified that direct and proxy review show the trusted origin and exact discovered issuer ending in `/tenant`. An issuer change blocked registration and exchange. Saved grants retained the reviewed issuer in consent and management after metadata changed.
- **Status:** resolved

### R93 — Current operator instructions still assume the former layout and fixed issuer

- **Severity:** minor
- **Where:** `docs/cloudflare.md:145–146`, `README.md:114–116`, `docs/interactive.md:122–126`, `tests/schema/fixtures.mjs:65–91`.
- **Problem:** The active expiry trial asks for `settings.storageTtl` with `00:10:00`. Applying it to the shipped backend failed Release `--validate` with “unknown property”. The guide checks only fenced JSON. The README and shared return guide also promise two exact paths for each assigned provider, although an omitted issuer leaves the fallback path unknown offline.
- **Resolution:** Validated the corrected `backendSession.storageTtl` trial with `10m` in the assembled guide checks. Compared documented callback guidance with the CLI for explicit and discovered issuers. The host checks and deployment guidance cover the three proxy trust modes.
- **Status:** resolved

### R94 — Outbound profile overrides and environment credentials lack traffic evidence

- **Severity:** major
- **Where:** `tests/schema/loader.test.mjs:354–363`, `tests/MCPGateway.Portal.Host.Tests/OAuthTests.BackendOAuth.cs:476–511`, `tests/MCPGateway.Portal.Host.Tests/OAuthTests.Configuration.cs:95–104`.
- **Problem:** The scope replacement example checks only validation success. The controlled token test uses an explicit registration and a file. The shared example replaces the Entra environment reference with a file. I found no positive outbound `clientSecretEnv` or `secretEnv` exchange, or captured authorization comparing replacement scopes with a second consumer. These required checks cannot detect a profile change leaking to its sibling or using the wrong credential source.
- **Resolution:** Repeated both file and environment profile traffic tests. The controlled authorization, token and MCP requests showed the intended per-consumer scope replacement, inferred pre-registration, header destinations and rotation after restart. The sibling kept its configured values and the disclosure checks passed.
- **Status:** resolved

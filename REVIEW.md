# REVIEW — open and resolved findings

> **Open findings.** M11a has [R40 and R41](#m11a--json-schemas-and-configuration-examples).
> The resolved M10 and M11 findings are preserved under [D040](DECISIONS.md).

**Review scope:** M10 through `e488e4d`, M11 through `65d9786`, M11a through `414ce96`
**Reviewer:** Codex
**Date:** 2026-12-19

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
- **Where:** `.vscode/settings.json:3–9`, `tests/schema/editor.test.mjs:77–102`
- **Problem:** The defaults association also matches `backends/defaults.json`, `policies/defaults.json` and `portals/defaults.json`. All three passed `--validate` with ID `defaults` in a synthetic graph. In both the checkout and a copied workspace, the JSON language service rejected their required `id` and suggested `trustedProxies`.
- **Resolution:** Select only the intended schema for each of these legal paths. Test all three and the graph's own `defaults.json` in both workspaces, including completion and diagnostics for valid and invalid files.
- **Status:** open

### R41 — Completion offers fields forbidden by the selected option

- **Severity:** minor
- **Where:** `config/schema.json:107–136,195–229,281–314`, `tests/schema/editor.test.mjs:69–102`
- **Problem:** After selecting `Authorization`, the editor offers a literal `value` alongside the required `secret`. It also suggests `clientId` and `clientSecret` for dynamic OAuth, `clientSecret` for metadata registration and `requiredScopes` for application policies. These choices lead to invalid configurations even though the editor offers them after the relevant selections.
- **Resolution:** Guide completion by the selected header, registration and caller kind. Test that the language service offers valid choices and omits the forbidden fields in these contexts, retains valid alternatives such as a public header literal and delegated scopes, and still diagnoses invalid combinations.
- **Status:** open

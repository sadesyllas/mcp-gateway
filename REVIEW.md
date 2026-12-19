# REVIEW — M11 findings

> M11 has open findings below. The four M10 findings remain resolved and
> are preserved under [D040](DECISIONS.md).

**Review scope:** M10 through `e488e4d`, M11 through `a81344e`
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
- **Where:** `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:259–288,354–357`, `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:58–66,97–116,138–144`
- **Problem:** Withdrawal changes only the approval set. A replacement login already in progress for that client still matches the grant generation. Its late completion replaces the shared grant, approves the withdrawn client again and removes the other clients' approvals. Earlier consent forms also lack a check for an intervening withdrawal. This contradicts [D041](DECISIONS.md).
- **Resolution:** Invalidate that client's earlier choices and pending replacements for this connection when withdrawal commits. Cover two replicas and simultaneous tabs, including a callback already waiting for a provider response. Verify that the shared grant and other clients' access survive, that the withdrawn client's lists and calls reflect removal, and that fresh consent works. Document the effect on pending sign-ins.
- **Status:** open

### R38 — Expired or superseded wizard steps can leave a blank page

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:253–282,307–338,354–356`
- **Problem:** A user returning after the provider step expires, or choosing Keep after another tab replaces the grant, can get an empty HTTP 400. These branches bypass the restart guidance used for a stale Finish form. The user has no indication whether to continue waiting or restart authorization.
- **Resolution:** Give these browser journeys sanitized restart guidance while rejecting the stale action. Check an expired provider return and a superseded choice across replicas. Verify that the page identifies the next action, issues no client code, exposes no provider data and preserves completed connections.
- **Status:** open

### R39 — Failed provider returns still appear as pending connections

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.OAuth/BackendWizard.cs:142–143,168–171,337–351`, `src/Libraries/MCPKoskino.Grants/PostgresGrant.cs:69–91,130–135`
- **Problem:** After claiming the one-use receipt, a missing required response issuer or empty authorization code ends the callback without retiring the receipt. The management page counts it as pending until expiry and offers Disconnect all clients even for a failed first login that can never complete.
- **Resolution:** Retire the affected receipt on terminal rejection. Extend the controlled callback tests to inspect the next management visit on another replica. Confirm that failed attempts disappear, independent live attempts stay visible, and existing grants and approvals remain unchanged.
- **Status:** open

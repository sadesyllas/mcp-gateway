# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M10 through `e7612d2`
**Reviewer:** Codex
**Date:** 2026-12-19

## M10 — Refresh and recovery

### R33 — Conflicting refresh responses permit unsafe reuse

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:285–296,348–365`
- **Problem:** A 403 or 429 with new credentials or `invalid_grant` allowed reuse of the original refresh token.
- **Resolution:** Verified that all four cases now require recovery after one refresh POST, with no MCP dispatch. Clear transient rejections preserve the grant.
- **Status:** resolved

### R34 — A timeout before connection can still delete a healthy grant

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:279–304`, `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:156–171`
- **Problem:** The new form guard handles immediate connection and TLS failures, but cancellation bypasses its check. In a two-replica test with 350-second access and a 360-second session, a list at +315 seconds hit its two-second timeout inside `SocketsHttpHandler.ConnectCallback` before it returned a stream. The owner left a marked lease. At +346 seconds the second replica treated takeover as uncertain, deleted the grant and requested reconnection. Four seconds of access remained. Neither replica sent a refresh form or an MCP request.
- **Resolution:** When a live owner can atomically prevent any form write, preserve the grant under D037 even on operation timeout. Verify unchanged approval, version and deadlines, no automatic retry and one successful refresh on later demand from the other replica. Keep the durable fence if transmission is possible or ownership or storage is uncertain. Retain the lost-reply and post-write timeout checks.
- **Status:** open

### R35 — A stale owner misses a successful takeover

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Connections/BackendAccess.cs:112–152`
- **Problem:** A former owner requested reconnection after another replica renewed the same approved generation.
- **Resolution:** Verified the former owner rereads the winner, including during an ongoing takeover. Both callers used the renewed bearer after one refresh POST, with one dispatch each.
- **Status:** resolved

### R36 — Connection setup can outlast the refresh deadline

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Backends/BackendOAuth.cs:279–285,330–338`
- **Problem:** The owner checks expiry before `SendAsync`. The form writer still releases the token if connection setup crosses the deadline. With one second left, advancing the controlled clock two seconds inside `ConnectCallback` before connecting to loopback Kestrel sent one complete refresh form after expiry. This happened separately with the shorter storage TTL and the absolute session cap. The stale result was discarded and no tool ran, but the provider already received the credential.
- **Resolution:** Enforce the effective lease deadline at the final point where the portal controls the form, as described in [D038](DECISIONS.md). Repeat both delayed connections and verify zero credential submissions, no grant revival and no tool dispatch. With five seconds left, the same two-second delay should still permit one refresh and one tool call. Treat any bytes already released as a potential rotation.
- **Status:** open

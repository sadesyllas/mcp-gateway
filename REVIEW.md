# REVIEW — resolved findings

> **No open findings.** Automatic approval review required preserving this
> record when M10 passed. The reviewer verified closure of all four findings.

**Review scope:** M10 through `e488e4d`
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

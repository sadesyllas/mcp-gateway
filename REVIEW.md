# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M9 through `55dcadb`
**Reviewer:** Codex
**Date:** 2026-12-19

## M9 — One interactive backend

### R31 — Shared defaults can expand both read-only examples

- **Severity:** major
- **Where:** `config/examples/cloudflare/cloudflare.json:12–15`, `config/examples/atlassian/atlassian.json:12–14`
- **Problem:** Both guides copy the deployment’s defaults. The profiles omit `allowAll`, so a valid shared `allowAll: true` overrides the intended restriction to named tools. With that default and a controlled Cloudflare provider, the portal listed `cf__future` alongside the three permitted tools and dispatched a direct call to it. The probe’s list check cannot enforce the portal’s access policy.
- **Resolution:** Explicitly disable `allowAll` in both profiles. Test them with permissive shared defaults. Require the exact Cloudflare list and zero dispatches for `execute`, differently cased names and any unlisted tool. Verify the Atlassian example remains restricted to site discovery.
- **Status:** open

### R32 — Managed credential selection resets the tool deadline

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Gateway/ToolGateway.cs:124–140`, `src/Libraries/MCPKoskino.Gateway/ToolOperation.cs:80–92`
- **Problem:** The M9 grant lookup can wait on PostgreSQL after the gateway starts the timeout. The initial call then creates a fresh full deadline and resets the timer. With a three-second backend timeout, a 1.7-second wait for the grant and a 1.85-second list delay, the controlled backend still received one tool POST. The call completed after 3.64 seconds. Continuations also inherit the extended deadline.
- **Resolution:** Start one call deadline before asynchronous credential selection. Charge that wait against the original budget and preserve the deadline through discovery, dispatch and all continuations. Add a managed-grant test where selection and discovery each fit separately but exceed the combined budget. Require a sanitized failure and zero tool POSTs, and verify a continuation cannot regain the elapsed time.
- **Status:** open

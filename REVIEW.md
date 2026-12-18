# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M3a through `525380f`
**Reviewer:** Codex
**Date:** 2026-12-18

## M3a — Entra Application ID URI and local HTTPS

### R12 — Malformed DNS identifiers pass validation

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Configuration/InteractiveAuthorization.cs:80–94`, `config/schema.json:141–145`
- **Problem:** With the synthetic local graph and valid disposable credentials, `--validate` returned success for `https://api-.example.org`, `https://api.example.org-` and a host of four 63-character labels. The URI parser classifies all three as DNS names. They violate the documented hostname contract for the scope prefix, including [hostname syntax](https://www.rfc-editor.org/rfc/rfc1035.html#section-2.3.1) and the [DNS length limit](https://www.rfc-editor.org/rfc/rfc1035.html#section-3.1). Operators can start the portal with a malformed identifier.
- **Resolution:** Reject trailing hyphens in hostname labels and names exceeding the DNS length limit. Align the schema and add negative configuration tests that report only the safe field location. Retain valid hyphenated names and the existing scope defaults.
- **Status:** open

### R13 — Interrupted installation can leave a trusted certificate behind

- **Severity:** major
- **Where:** `scripts/mac_client.py:41–57`, `docs/local-https.md:101–108`
- **Problem:** The installer records ownership after adding the certificate. With a simulated successful keychain add and an interrupted marker write, `remove` left the certificate trusted and the next install refused it as pre-existing. The documented recovery command cannot undo this partial installation.
- **Resolution:** Make ownership recoverable across interruption while preserving pre-existing trust. Simulate an interruption after the add, a failed add and an existing unrelated certificate. Verify repeated removal and reinstallation recover safely and only the installer’s own trust entry can be removed.
- **Status:** open

### R14 — A stale tunnel socket blocks setup and teardown

- **Severity:** minor
- **Where:** `scripts/local_https.py:80–89,116–120`
- **Problem:** After an unclean tunnel exit, a socket file can remain without a listener. With a bound then closed Unix socket in a temporary fixture, `ssh -O exit` returned 255. Both `up` and `down` aborted. The latter never reached Compose cleanup, leaving the stack running.
- **Resolution:** Recover from a verified stale project socket without disturbing other listeners or silently ignoring failures to close a live tunnel. Exercise setup and teardown with a stale socket and verify normal repeated cleanup still passes.
- **Status:** open

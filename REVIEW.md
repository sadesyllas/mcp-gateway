# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M3 through `d156ee3`
**Reviewer:** Codex
**Date:** 2026-12-18

## M3 — OAuth proxy and reference tokens

### R10 — Browsers cannot submit the wizard

- **Severity:** blocker
- **Where:** `src/Libraries/MCPKoskino.OAuth/OAuthEndpoints.cs:54–56`, `EntraSignIn.cs:165–177`, `tests/MCPKoskino.Portal.Host.Tests/OAuthTests.cs:268–276,295–296`
- **Problem:** The wizard sets `Referrer-Policy: no-referrer`. Under the [Fetch Origin rules](https://fetch.spec.whatwg.org/#origin-header), a normal form POST then sends `Origin: null`. Chrome 159 reproduced that header on a local same-origin form. Kestrel returned 403 for a valid wizard cookie and CSRF value with that header. The same submission with the canonical origin returned a code. The HTTP helper omits Origin, hiding the failure for both Finish and Cancel.
- **Resolution:** Make the wizard submit with the canonical origin while protecting callback codes and state from referrers. Preserve the existing rejection of null and foreign origins. Exercise Finish and Cancel in a browser against a controlled sign-in flow. Confirm the former returns one code and the latter returns only a denial, with no callback secrets in referrers.
- **Status:** open

### R11 — Concurrent redemption can expose request credentials in diagnostics

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.OAuth/OAuthEndpoints.cs:73–86,229–239`, `tests/MCPKoskino.Portal.Host.Tests/OAuthTests.cs:511–531`
- **Problem:** Posting the same valid code simultaneously to two Kestrel replicas sharing PostgreSQL produced a 400 and a 500 in 10 of 20 trials. An OpenIddict `ConcurrencyException` escapes the token endpoint. With `ASPNETCORE_ENVIRONMENT=Development`, the exception page echoed the exact seeded Cookie value and a stack trace. The sequential replay check misses this case.
- **Resolution:** Handle racing redemptions as single-use exchanges. Return a sanitized [OAuth grant error](https://www.rfc-editor.org/rfc/rfc6749#section-5.2) for replay and keep request credentials out of diagnostics in every environment. Test simultaneous redemption across replicas, confirming at most one token is issued, no unhandled 500 occurs and no seeded cookie, code or verifier appears in error responses or diagnostics.
- **Status:** open

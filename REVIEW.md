# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M3b through `876fe76`
**Reviewer:** Codex
**Date:** 2026-12-19

## M3b — Private local environment and configurable mounts

### R15 — Mac path aliases bypass isolation

- **Severity:** major
- **Where:** `scripts/local_profile.py:31–45`, `scripts/local_https.py:182–188`
- **Problem:** On the case-insensitive Mac volume, resolving paths and comparing their spelling missed aliases. With an isolated environment, `MCPKOSKINO_CONFIG_DIR` pointing to `CLIENT-SECRETS` passed preparation. The normal Colima portal UID could read the synthetic workload file under `/app/config`. In a disposable copy of the scripts, selecting `checkout/secrets` beneath a directory named `Checkout` also wrote generated database and OAuth files into the mock checkout.
- **Resolution:** Check filesystem identity and ancestry across protected roots, including paths whose final components have yet to be created. Reject aliases before preparing files, saving secrets or running Compose. Add Mac regression checks for the workload directory, the checkout and controlled/private separation. Verify no file appears in the checkout and ordinary overrides still work.
- **Status:** open

### R16 — A different environment's client directory can enter the graph mount

- **Severity:** major
- **Where:** `scripts/local_profile.py:36–57`, `compose.https.yaml:11–17`
- **Problem:** Only the active environment's client path participates in the overlap check. With two separate synthetic environments, selecting the second with `MCPKOSKINO_LOCAL_DIR` and mistakenly selecting the first environment root with `MCPKOSKINO_CONFIG_DIR` passed preparation. The normal Colima portal UID could read `/app/config/client-secrets/entra_test_workload_secret`. Validation happens after the bind exposes the whole directory.
- **Resolution:** Keep client-only directories and workload files out of every graph bind, including when a configuration override names another environment, its client directory or an enclosing directory. Cover the two-environment case with a distinct marker and verify rejection before a portal container can access it. Retain normal independent graph, credential and TLS overrides.
- **Status:** open

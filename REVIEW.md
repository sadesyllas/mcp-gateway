# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M1 through `6f9ffd8`
**Reviewer:** Codex
**Date:** 2026-12-18

## M1 — Configuration and trusted routing

### R1 — Malformed property names abort startup

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Configuration/Field.cs:40–41`, `ConfigurationLoader.cs:100`, `AuthenticationReader.cs:12`
- **Problem:** Appending `"\uD800": true` to the example search backend or its `auth` object makes `--validate` abort with an unhandled `InvalidOperationException` and a stack trace. Looking up `id` or `mode` can decode property names before the existing object check. Startup therefore never exposes the expected readiness diagnostic.
- **Resolution:** Handle malformed names during property lookup. Cover both cases with a validation exit of 1, liveness still available and readiness returning 503 with a safe object location and no raw exception.
- **Status:** open

### R2 — Ambiguous proxy addresses change which peer is trusted

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Configuration/ConfigurationLoader.cs:17–23`
- **Problem:** `010.0.0.1` loads as `::ffff:8.0.0.1`. The parser also accepts `127.1` and strips the port from `[::1]:443`. An operator can grant forwarding trust to an unintended peer despite the exact-IP contract.
- **Resolution:** Reject ambiguous IPv4 forms and addresses with ports before normalizing trusted peers. Test these cases, ordinary dotted decimal, IPv6 and equivalent mapped addresses.
- **Status:** open

### R3 — Empty duplicate headers bypass single-value validation

- **Severity:** major
- **Where:** `src/Hosts/MCPKoskino.Portal.Host/PortalRouting.cs:22–25,36–38`
- **Problem:** Kestrel requests with the canonical `Origin` and a second empty `Origin` passed the origin check. A trusted peer could also supply a valid forwarded host or scheme alongside an empty duplicate. `StringValues.ToString()` discards empty entries when joining values.
- **Resolution:** Require exactly one value for each present Origin and each trusted forwarding field. Test separate HTTP header lines with an empty duplicate, requiring 403 for invalid Origin and no portal dispatch for ambiguous trusted forwarding.
- **Status:** open

### R4 — The loader accepts durations outside the versioned contract

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Configuration/ConfigurationLoader.cs:162–168`, `config/schema.json:22`
- **Problem:** The schema and guide require a full clock component. The validation command accepts `"2"` as a session cap and the loaded cap is 48 hours. `"02:00"` and `"00:00:02."` also pass. This can silently extend credential lifetimes.
- **Resolution:** Enforce the documented duration syntax and positive range in the shared loader. Test malformed values in defaults and overrides, as well as valid days and fractional seconds.
- **Status:** open

### R5 — IPv6 site-local literals bypass private destination opt-in

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Configuration/Destination.cs:39–41`
- **Problem:** `https://[fec0::2]/mcp` passes validation without `allowPrivate` even though .NET classifies the literal as IPv6 site-local. The IPv6 check covers unique-local addresses but overlooks site-local ones.
- **Resolution:** Reject site-local literals by default. Add regression tests for IPv6 site-local and unique-local endpoints without opt-in and verify metadata remains forbidden with opt-in.
- **Status:** open

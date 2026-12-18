# REVIEW — open findings

> Reviewer-owned. The implementer fixes the issues below. The reviewer verifies
> closure, maintains Reviewed and removes this file when all findings are resolved
> and the affected milestones pass review.

**Review scope:** M2 through `fe0c441`
**Reviewer:** Codex
**Date:** 2026-12-18

## M2 — Direct Entra authentication and policy

The following cases used Kestrel and the controlled Entra provider with synthetic
signed tokens. Each changed one aspect of an otherwise authorized request.

### R6 — Signing keys can authorize a different tenant

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Identity/DirectEntra.cs:34–52`, `EntraClaims.cs:15–18`
- **Problem:** A tenant A token returned 200 when discovery and the signing JWK both named tenant B as issuer. A missing or blank JWK issuer also returned 200. The library's [issuer validation](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/blob/8.23.0/src/Microsoft.IdentityModel.Validators/AadTokenValidationParametersExtension.cs#L79-L116) permits these cases. Checking the token against the portal's tenants alone leaves the signing key's tenant scope unverified.
- **Resolution:** Require the [signing key issuer](https://learn.microsoft.com/en-us/entra/identity-platform/access-tokens#validation-of-the-signing-key-issuer) to match the verified token issuer exactly, allowing the Entra tenant placeholder with the verified tenant ID. Test 401 for all three cases, success for matching tenant-specific and templated keys, and continued key rotation.
- **Status:** open

### R7 — Malformed identity claims match authorized GUIDs

- **Severity:** major
- **Where:** `src/Libraries/MCPKoskino.Identity/EntraClaims.cs:30–38,53–54`
- **Problem:** With `00444444-4444-4444-8444-444444444444` allowed, an app token whose `azp` started with `0x444444-` and had the same suffix returned 200. The GUID parser also accepted a leading plus sign in `oid` and trimmed spaces around a required group ID. These malformed claims can become the same principal, client or group as a valid identifier.
- **Resolution:** Validate signed GUID claims consistently as nonempty GUIDs in standard hyphenated hexadecimal form. Test 401 for the malformed client, object and group IDs, and success for ordinary GUIDs.
- **Status:** open

### R8 — String lifetime claims pass validation

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Identity/EntraClaims.cs:26–39,56–57`
- **Problem:** Encoding either `exp` or `nbf` as a JSON string containing the timestamp returned 200. The validator coerces those strings despite the [JWT NumericDate requirement](https://www.rfc-editor.org/rfc/rfc7519#section-4.1.4) and the requirement to reject malformed credentials.
- **Resolution:** Check the signed JSON types for expiry and any supplied not-before timestamp. Cover both quoted timestamps with 401 tests and retain numeric lifetime and exact-expiry coverage.
- **Status:** open

### R9 — A valid Bearer separator causes a challenge

- **Severity:** minor
- **Where:** `src/Libraries/MCPKoskino.Identity/DirectEntra.cs:93–96`
- **Problem:** A single valid Authorization header with two spaces between `Bearer` and the JWT returned 401. [RFC 6750 §2.1](https://www.rfc-editor.org/rfc/rfc6750#section-2.1) permits one or more spaces. The compact-token check treats the second space as part of the credential.
- **Resolution:** Accept multiple ASCII spaces between the scheme and token. Test success with two spaces, keeping empty credentials, embedded token whitespace and duplicate credentials rejected.
- **Status:** open

# Verify one read-only Atlassian connection

This supervised check uses a real provider. Start with a permitted test site,
a different Atlassian account from the Entra user and approval to register a
public backend client. Confirm that the organization permits the exact HTTPS
origin `https://auth.mcpgateway.test` and the applicable callback below under
[Atlassian's domain rules](https://support.atlassian.com/security-and-access-policies/docs/available-atlassian-mcp-server-domains/).
A local hostname is not automatically approved. Stop if registration or
redirect policy refuses this address.

| Purpose | Exact callback |
| --- | --- |
| Entra proxy web sign-in | `https://auth.mcpgateway.test/signin-entra` |
| Atlassian dynamic client with advertised response `iss` | `https://auth.mcpgateway.test/signin-backend` |
| Atlassian dynamic client otherwise | `https://auth.mcpgateway.test/signin-backend/0cd98a7b927ac1d455c46a8be02ae09a4eaf2af3c76ea44abefef9b406fe2143` |
| Existing public portal client | `http://127.0.0.1:38081/return` |

The HTTPS backend callback returns the user from Atlassian to MCPGateway.
Select the [one exact callback](interactive.md#shared-backend-return)
for the configured issuer using its current metadata. The
loopback address receives a separate portal code in the local client
after **Finish**. Changing the client's loopback registration cannot
resolve an Atlassian consent block. An organization administrator must
permit the HTTPS return under the organization’s MCP domain policy.
See [Atlassian’s consent troubleshooting guide](https://support.atlassian.com/rovo/kb/fix-oauth-consent-block-for-atlassian-rovo-mcp-server-in-atlassian-cloud).

The [example](../config/examples/atlassian/atlassian.json) uses the issuer
from [v2 resource metadata](https://mcp.atlassian.com/.well-known/oauth-protected-resource/v2/mcp).
The [path-specific issuer document](https://auth.atlassian.com/.well-known/oauth-authorization-server/VCeDsk8ZHncYF1g234fKtc4lNipbBhu3)
advertises S256, dynamic registration and public token authentication.
Check these before connecting. The origin-level legacy document describes
another endpoint. The example requests only the [three base scopes](https://support.atlassian.com/rovo/kb/mcp-v2-oauth-required-base-scopes-for-custom-clients/)
and allows only [site discovery](https://support.atlassian.com/atlassian-ai-gateway/docs/supported-tools/).
The explicit `tools.allow` list replaces any shared allowlist. No product-specific tool or write scope is needed for this probe.

## Run with a temporary local profile

Use the [prepared private deployment](local-https.md#save-credentials-and-run)
and existing local TLS files. Free ports 18443, 443 and 38081 first. From
the checkout in a fresh shell, the following example uses the default private
source paths, copies only configuration into a separate project and reuses
the existing secret mounts read-only. Keep the shell open through teardown.

```zsh
umask 077
installation="$(scripts/local_https.py home)" || exit 1
source_profile="$installation/environments/local"
trial="$(mktemp -d "$installation/m9.XXXXXX")" || exit 1
export MCPGATEWAY_LOCAL_DIR="$trial"
export MCPGATEWAY_CONFIG_DIR="$trial/config"
export MCPGATEWAY_SECRET_DIR="$source_profile/secrets"
mkdir -p "$trial/config"/{backends,portals}
cp "$source_profile/config/defaults.json" "$trial/config/"
cp -R "$source_profile/config/"{policies,clients,entra} "$trial/config/"
if [[ -f "$source_profile/config/identities.json" ]]; then
  cp "$source_profile/config/identities.json" "$trial/config/"
fi
cp "$source_profile/config/portals/cloudflare-mcp.json" "$trial/config/portals/"
cp config/examples/atlassian/atlassian.json "$trial/config/backends/"
```

In the **temporary** `$trial/config/portals/cloudflare-mcp.json` set
`"backends": [{"name":"atlassian"}]`. Retain the current policy and registrations.
Check which existing public registration permits the numeric loopback
callback above. Use `--client-id python` below for the [Python registration](client-verification.md#prepare-a-live-run)
or omit that argument for `cli`. Run each step after the previous succeeds.

Run `new-project` once for this fresh trial directory only. This explicitly
selects a separate disposable database with the existing secret mounts.
Skip that step when resuming the trial with its original project file.

```zsh
scripts/local_https.py new-project
scripts/local_https.py validate
scripts/local_https.py up --deployment
```

Enable the trusted [Mac loopback relay](local-https.md#enable-ordinary-mac-clients-on-port-443)
in another terminal. Verify the canonical readiness URL. In the trial shell run

```zsh
python3 tests/https/atlassian.py --client-id python
```

Open the printed loopback start link in the trusted browser. Sign in with
Entra and check the client ID. Choose **Allow and connect** only after
confirming the displayed destination and scopes. At Atlassian verify the
different account, select the intended site, review permissions and
consent. Choose **Finish** within ten minutes. Keep the account, site,
callback URLs with parameters and any provider output private.

The client checks the callback, issuer and state, redeems the code with S256,
requires the sole listed tool to be `atl__getAccessibleAtlassianResources`
and invokes it once with empty arguments. It keeps the reference in memory
and reports only success or failure. Confirm site and account in the browser.
Record only the client version, MCP revision, registration method, redirect
acceptance, confirmation of site selection and whether list and call passed.
A failed or ambiguous call ends the check without retrying.

Stop the relay, then run `scripts/local_https.py down --deployment` in the
trial shell. This removes the trial database, containers and local image.
Discard the temporary configuration privately. Close the trial shell to
clear overrides. Local teardown leaves the provider registration and
consent in place. Manage those separately at Atlassian.

## Verification status on 2026-12-19

This run used the former portal-specific callback. Approval and verification
of the shared return remain outstanding.

A live Colima trial with the Python 3.14.6 client passed verified HTTPS,
Entra sign-in, v2 metadata checks and dynamic public registration. The
provider returned the exact HTTPS callback and authentication method
`none`. The portal stored the protected public ID. Earlier registration
attempts rejected locally may leave unused clients at the provider.

Organization policy blocked the HTTPS redirect at consent. No backend
grant was issued. Site selection, authorization with a different backend
identity, and a real MCP 2026-07-28 list and permitted call remain unverified.
The trial listeners, database, pending state, image and temporary configuration
were removed. Start a fresh trial after organization approval.

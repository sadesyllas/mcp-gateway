# Verify a read-only Cloudflare connection

Use the [Cloudflare API MCP server](https://developers.cloudflare.com/agents/model-context-protocol/cloudflare/servers-for-cloudflare/)
and a personal account you can authorize. Keep the existing Entra proxy
registration and the local portal name `atlassian-mcp`. The two accounts
are independent. The [example](../config/examples/cloudflare/cloudflare.json)
uses backend ID `cloudflare` and tool prefix `cf`.

| Browser step | Exact return address |
| --- | --- |
| Entra sign-in to the portal | `https://auth.mcpkoskino.test/signin-entra` |
| Cloudflare to the portal with advertised response `iss` | `https://auth.mcpkoskino.test/signin-backend` |
| Cloudflare to the portal otherwise | `https://auth.mcpkoskino.test/signin-backend/87c63625eca58aae8dcdaed647b9f5f2dee9f27d0ae35f58901fa90953a85715` |
| Portal to the local client after **Finish** | `http://127.0.0.1:38081/return` |

The portal checks the [resource metadata](https://mcp.cloudflare.com/.well-known/oauth-protected-resource/mcp)
for `https://mcp.cloudflare.com/mcp` and the [issuer metadata](https://mcp.cloudflare.com/.well-known/oauth-authorization-server)
for `https://mcp.cloudflare.com`. It dynamically registers a public client
with the [one exact backend return](interactive.md#shared-backend-return)
selected by issuer metadata and authentication method `none`.
It requests S256 and binds the code exchange to the resource. Check the
configured issuer and return address before authorizing a real client.

Select **Minimal**. The requested resource permissions are `user:read` and
`account:read`. The example explicitly includes `offline_access` for refresh
because the issuer advertises it separately. The portal rejects additional
scopes. Stop if the provider asks for broader access. The portal allows
exactly `whoami`, `search` and `docs`. It denies `execute` and all other names
on both lists and calls. The profile explicitly sets `allowAll` to `false`
even when the shared defaults allow all tools.

## Run with a temporary local profile

Prepare the [private local environment](local-https.md#save-credentials-and-run)
and trust its local TLS certificate first. Free ports 443, 18443 and 38081.
Use a fresh shell in the checkout. The commands below assume the default
private paths. Only configuration is copied. The deployment mounts the
existing secrets read-only.

```zsh
umask 077
installation="$(scripts/local_https.py home)" || exit 1
source_profile="$installation/environments/local"
trial="$(mktemp -d "$installation/m9cf.XXXXXX")" || exit 1
export MCPGATEWAY_LOCAL_DIR="$trial"
export MCPGATEWAY_CONFIG_DIR="$trial/config"
export MCPGATEWAY_SECRET_DIR="$source_profile/secrets"
mkdir -p "$trial/config"/{backends,portals}
cp "$source_profile/config/defaults.json" "$trial/config/"
cp -R "$source_profile/config/policies" "$trial/config/"
cp "$source_profile/config/portals/atlassian-mcp.json" "$trial/config/portals/"
cp config/examples/cloudflare/cloudflare.json "$trial/config/backends/"
```

Edit only the copies in the trial. Set `"callbackOrigin": "https://auth.mcpkoskino.test"`
in `$trial/config/defaults.json` and `"backends": ["cloudflare"]` in
`$trial/config/portals/atlassian-mcp.json`. Keep the original policy and
client registrations. Check the [public loopback redirects](client-verification.md#prepare-a-live-run).
Confirm that the effective session and storage caps are both 24 hours for
the refresh check. Run each step after the previous succeeds.

Run `new-project` once for this fresh trial directory only. This explicitly
selects a separate disposable database with the existing secret mounts.
Skip that step when resuming the trial with its original project file.

```zsh
scripts/local_https.py new-project
scripts/local_https.py validate
scripts/local_https.py up --deployment
```

Start the [Mac loopback relay](local-https.md#enable-ordinary-mac-clients-on-port-443)
in another terminal. Verify the canonical readiness URL with normal TLS checks.
In the trial shell, run the probe with the existing [Python registration](client-verification.md#prepare-a-live-run).
Use `--client-id cli` instead if that public client permits the numeric
loopback return address.

```zsh
python3 tests/https/cloudflare.py --client-id python --check call
```

Open the printed loopback link in the trusted browser. Sign into Entra,
check the client, destination and scopes and choose **Allow and connect**.
At Cloudflare, check the personal account privately, review **Minimal**
and consent only if correct. Choose **Finish** within ten minutes.

The local client verifies the portal callback, issuer and state, exchanges
the code with S256 and checks that the full catalog is exactly `cf__docs`,
`cf__search` and `cf__whoami`. It calls only `cf__whoami`, once, with empty
arguments. It keeps the portal credential in memory and prints only status.
A failed or ambiguous call ends the check without a retry. Keep personal
details, response data and authorization URLs out of logs and reports.

## Supervised acceptance

Use the check below for each phase. Only the ordinary `--check call` above
(the default) invokes a tool. All other checks list only. Leave authorization
and consent to the user. Never paste the browser URL, callback or output into
chat. If the user is available, also overlap two login tabs for different
clients. Verify that each shows the expected portal and client and that
**Finish** returns to the matching client. Never authorize a different
client to resolve a timeout.

1. Before connecting, run `python3 tests/https/cloudflare.py --client-id python --check skip`.
   Sign in through the common Entra return, choose **Skip**, then **Finish**.
   Expect a successful empty list. A failed request does not count.
2. Connect with the default check above. Use the other [registered clients](client-verification.md#exercise-each-client)
   in separate disposable profiles. Check Skip before each client's first
   approval. Approve the retained connection explicitly on the next login.
   Verify the exact filtered list each time access is granted.
3. To [verify refresh](interactive.md#refresh-and-recovery), leave the stack,
   session cap and storage TTL unchanged. Stop client activity until the
   provider access token expires naturally. Start a fresh portal login with
   `python3 tests/https/cloudflare.py --client-id python --check list`.
   Choose **Keep** and **Finish**. Require the exact list and a successful
   `Refresh` event. If refresh was withheld, verify loss of access instead,
   then reconnect with the same minimum permissions. Do not inspect tokens
   or capture provider responses.
4. Tear down the trial as below. Start a separate project from fresh copies.
   Before validation, add `"storageTtl": "00:10:00"` inside `settings` in the
   trial's `cloudflare.json`. Keep the same permissions and tool policy.
   Run `python3 tests/https/cloudflare.py --client-id python --check expiry`.
   Connect and finish promptly. Once the list passes, wait ten minutes
   without using the connection. Press Return to require an empty list with
   the original portal credential. A portal 401 means the check is incomplete.
5. Run `python3 tests/https/cloudflare.py --client-id python --check disconnect`.
   Reconnect and verify the list. Stay signed in, open
   [Connections](https://atlassian-mcp.mcpkoskino.test/connections) in the same
   browser and review the impact of **Disconnect all clients**. Confirm only
   for this trial connection. Press Return before the new TTL elapses.
   Require an empty list and a successful `Disconnect` event. Check
   `ProviderRevocation` separately. Local disconnect can succeed even when
   provider revocation fails.

## Teardown

Stop the relay, then run `scripts/local_https.py down --deployment` in the
trial shell. This removes its tunnel, containers, database and local image.
Discard the temporary profile and close the trial shell to clear overrides.
Local teardown leaves the public registration and any consent at Cloudflare.
Manage them separately with the provider.

## Verification on 2026-12-19

This run used the former portal-specific callback. Verification of the
shared return with a live account remains outstanding.

On Colima, the CPython 3.14.6 standard-library probe used an existing public
portal registration and MCP 2026-07-28. Verified HTTPS, Entra sign-in, both
discovery documents, public dynamic backend registration, S256, the exact
backend callback, response issuer and resource binding passed. After an
initial exchange failed the portal's strict bearer check, a fresh authorization
used the same protected registration and [opaque token validation](interactive.md#connect-backends).
The user confirmed **Minimal** and the intended personal account privately.
The grant, exact filtered list and one read-only call passed. The trial's
effective `allowAll` was already `false`. Making that setting explicit preserves
the verified policy. Controlled tests cover permissive shared defaults.

### Refresh on 2026-12-19

At 17:43 UTC the same CPython 3.14.6 client used MCP 2026-07-28 and the
original portal registration. The user signed in to Entra again and approved
the retained connection. The original grant had been established more than
two hours earlier. The probe left its deadlines unchanged.

The portal recorded one successful refresh before returning the exact three
permitted tools. The single read-only `cf__whoami` call succeeded. The
protected registration count remained one. No new Cloudflare authorization
or additional permissions were needed. The provider granted refresh, so
[controlled tests](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Refresh.cs)
cover reconnection when it is withheld. The isolated local volume, temporary
profile, listeners, containers, network and local image were removed.

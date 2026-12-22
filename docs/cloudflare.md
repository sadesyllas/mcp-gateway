# Verify a read-only Cloudflare connection

Use the [Cloudflare API MCP server](https://developers.cloudflare.com/agents/model-context-protocol/cloudflare/servers-for-cloudflare/)
and a personal account you can authorize. Keep the existing Entra proxy
registration and use the local portal name `cloudflare-mcp`. The two accounts
are independent. The [example](../config/examples/cloudflare/cloudflare.json)
uses backend ID `cloudflare` and tool prefix `cf`.

| Browser step | Exact return address |
| --- | --- |
| Entra sign-in to the portal | `https://auth.mcpgateway.test/signin-entra` |
| Cloudflare to the portal with advertised response `iss` | `https://auth.mcpgateway.test/signin-backend` |
| Cloudflare to the portal otherwise | `https://auth.mcpgateway.test/signin-backend/87c63625eca58aae8dcdaed647b9f5f2dee9f27d0ae35f58901fa90953a85715` |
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

The [supervised check on 2026-12-21](#supervised-verification-on-2026-12-21)
used `https://cloudflare-mcp.mcpgateway.test/mcp` and the shared returns
above. Earlier trials used the former local addresses.

## Run with a temporary local profile

Prepare the [private local environment](local-https.md#save-credentials-and-run)
and use a trusted certificate covering both names. For independent staging
before permanent migration, follow [temporary two-name HTTPS](#temporary-two-name-https)
below before creating the trial. A retained private installation needs only
its existing graph and valid credential files for this isolated trial.
Leave the original project stopped. Free ports 443, 18443 and 38081. Claude Code
also needs port 37841. Verify that the proxy app has the exact Web
redirect shown above and that the private service files already exist.
Use a fresh shell in the checkout, or continue in the same shell after
the temporary TLS setup. The commands below assume the default private
paths. Only configuration is copied. The deployment mounts the existing
secrets read-only. Choose the correct portal copy command before running
the block. If the private profile uses the former addresses, see below.

```zsh
umask 077
installation="$(scripts/local_https.py home)" || exit 1
source_profile="$installation/environments/local"
trial="$(mktemp -d "$HOME/mcpgateway-cf.XXXXXX")" || exit 1
export MCPGATEWAY_LOCAL_DIR="$trial"
export MCPGATEWAY_CONFIG_DIR="$trial/config"
export MCPGATEWAY_SECRET_DIR="$source_profile/secrets"
mkdir -p "$trial/config"/{backends,portals}
cp "$source_profile/config/defaults.json" "$trial/config/"
cp -R "$source_profile/config/policies" "$trial/config/"
cp "$source_profile/config/portals/cloudflare-mcp.json" "$trial/config/portals/"
cp config/examples/cloudflare/cloudflare.json "$trial/config/backends/"
```

If the private installation still uses the former addresses, **replace**
the portal copy command with the following one. This is a new, isolated
trial. Do not mount the retained database or edit the private graph.

```zsh
cp "$source_profile/config/portals/atlassian-mcp.json" "$trial/config/portals/cloudflare-mcp.json"
```

Edit only the copies in the trial. In the copied portal set `id` to
`cloudflare-mcp`, `hosts` to `["cloudflare-mcp.mcpgateway.test"]` and
`origin` to `https://cloudflare-mcp.mcpgateway.test`. Set `"callbackOrigin": "https://auth.mcpgateway.test"`
in `$trial/config/defaults.json` and `"backends": ["cloudflare"]` in
`$trial/config/portals/cloudflare-mcp.json`. Keep the original policy and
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
For full [supervised acceptance](#supervised-acceptance), check Skip first.
For a single list and call, run the probe in the trial shell with the
existing [Python registration](client-verification.md#prepare-a-live-run).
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
clients. Leave the first wizard open until the second displays its own
client. Verify that each shows the expected portal and client and that
**Finish** returns to the matching client. A client can time out before
the portal does. In the supervised run Claude Code stopped waiting after
five minutes. Start a fresh login for that client if necessary.

1. Before connecting, run `python3 tests/https/cloudflare.py --client-id python --check skip`.
   Sign in through the common Entra return, choose **Skip**, then **Finish**.
   Expect a successful empty list. A failed request does not count.
2. Connect with the default check above. Use the other [registered clients](client-verification.md#exercise-each-client)
   in separate disposable profiles. Check Skip before each client's first
   approval. Approve the retained connection explicitly on the next login.
   Verify the exact filtered list each time access is granted. If a
   status-only command hides the list, record that limitation and check
   the portal's discovery and list outcomes separately. A Connected
   indicator alone cannot verify the catalog.
3. To [verify refresh](interactive.md#refresh-and-recovery), leave the stack,
   session cap and storage TTL unchanged. Stop client activity until the
   provider access token expires naturally. The Connections screen can
   report **Access token expired. Refreshes on next use.** The stored
   grant's retention deadline is a separate limit. Do not inspect
   credentials to determine the access lifetime. Start a fresh portal login with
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
   [Connections](https://cloudflare-mcp.mcpgateway.test/connections) in the same
   browser and sign into Entra if prompted. Open **Manage** on
   `cloudflare/default`, choose **Disconnect everywhere** and review
   the affected portals and clients.
   Only the trial's `oauth:python` client should have access.
   Confirm with the red **Disconnect everywhere** button only if the scope is
   correct. Look for **Disconnected locally for all clients.** Keep the
   portal session active and press Return before the new TTL elapses.
   Require an empty list and a successful `Disconnect` event. Check
   `ProviderRevocation` separately. Local disconnect can succeed even when
   provider revocation fails.

## Teardown

Stop the relay, then run `scripts/local_https.py down --deployment` in the
trial shell. This removes its tunnel, containers, database and local image.
Discard only this trial's directory. If running another trial, repeat the
copy and project steps with a new directory. Keep any [temporary HTTPS
installation](#temporary-two-name-https) until you remove its trust and host
entries. Close the trial shell afterward to clear overrides.
Local teardown leaves the public registration and any consent at Cloudflare.
Manage them separately with the provider.

## Temporary two-name HTTPS

This optional Mac procedure leaves the existing controlled folder, trust
marker and private environment in place. It requires the user to approve
temporary host and Keychain changes. The controlled smoke test exercises
the two names with its own leaf. It does not establish browser trust or
verify either live provider.

Use a fresh shell with no local directory overrides and no running relay
or portal. Confirm the [Colima prerequisites](local-https.md) and check
both names with `dscacheutil`. An absent mapping or an existing
`127.0.0.1` mapping is expected. Stop if a name resolves elsewhere.
Do not delete an existing profile or replace its certificate. Create a
separate installation under the Colima-shared home directory. Keep this
shell and the private temporary directory until removal succeeds.

```zsh
umask 077
tls_trial="$(mktemp -d "$HOME/mcpgateway-tls.XXXXXX")" || exit 1
MCPGATEWAY_HOME_DIR="$tls_trial" scripts/local_https.py up
MCPGATEWAY_HOME_DIR="$tls_trial" tests/https/smoke.py --running
MCPGATEWAY_HOME_DIR="$tls_trial" scripts/local_https.py down
```

Check each result before continuing. On a failed smoke test, stop the
disposable stack with the same `down` command and resolve the failure.
Only after success, the user can run these in the same shell.

```zsh
MCPGATEWAY_HOME_DIR="$tls_trial" scripts/mac_client.py install
export MCPGATEWAY_TLS_DIR="$tls_trial/cloudflare-mcp"
```

The installer reuses matching loopback entries, tags any missing ones
and verifies the two-name leaf. The home override applies to individual
commands only. The [temporary local profile](#run-with-a-temporary-local-profile)
therefore still finds the original private installation. Start the relay
only after deployment starts and [verify both names, bindings and TLS](local-https.md#enable-ordinary-mac-clients-on-port-443).
Run just the relay command in the other terminal, without another install.

After both trials and their teardown, or after a partial installation,
undo only the trial integration in the original shell.

```zsh
MCPGATEWAY_HOME_DIR="$tls_trial" scripts/mac_client.py remove
unset MCPGATEWAY_TLS_DIR
```

Keep the directory intact if removal fails. Confirm the prior mappings
are unchanged and both listeners stopped before discarding the temporary
installation. Never print private configuration or certificate material.

### Resume a staged trial

Use this only for projects **already migrated** to the new names and
matching leaf. For an older isolated root such as `~/.mcpgateway-https`,
leave it intact and use a fresh temporary installation above, or follow
[the retained cutover](local-https.md#change-the-local-addresses)
with that root selected. Never reuse old registrations as evidence.

The two-name leaf lasts 30 days. Stopping the controlled project leaves
its files available for reuse. If a separate installation and two private
projects were already prepared, retain those directories and project IDs.
For example, with installation `~/.mcpgateway-https` and projects
`trials/default` and `trials/short` under it, use a fresh terminal in the checkout.
Check the paths first. Do not repeat `new-project`.

```zsh
tls_trial="$HOME/.mcpgateway-https"
installation="$(scripts/local_https.py home)" || exit 1
export MCPGATEWAY_TLS_DIR="$tls_trial/cloudflare-mcp"
export MCPGATEWAY_LOCAL_DIR="$tls_trial/trials/default"
export MCPGATEWAY_CONFIG_DIR="$MCPGATEWAY_LOCAL_DIR/config"
export MCPGATEWAY_SECRET_DIR="$installation/environments/local/secrets"
scripts/local_https.py validate
```

Install the certificate once with the scoped command above if needed.
Verify both names and the intended project before `scripts/local_https.py up --deployment`.
Start the relay and check readiness. Complete [supervised acceptance](#supervised-acceptance)
for that project and stop the relay before teardown. For the second project
repeat the setup with `trials/short` in place of `trials/default`. Keep the old
installation separate. Use the same `tls_trial` override for removal before
moving or renewing the staged certificate.

## Supervised verification on 2026-12-21

The operator confirmed the proxy Web redirect, installed a temporary
two-name certificate and started the loopback relay. Both names resolved
only to `127.0.0.1` and served the exact staged leaf over trusted macOS
HTTPS. Readiness returned 200 on the portal and 404 on the restricted
callback host. The isolated project used a fresh PostgreSQL volume and
read-only service credentials. It inherited no backend registrations,
grants or approvals.

Public discovery matched the configured resource and issuer. It advertised
public registration, S256, the requested scopes and response issuer support.
That metadata selects `https://auth.mcpgateway.test/signin-backend`.
The gateway requires that exact path and matching issuer on return.
The successful end-to-end flow exercised the shared Entra return
`https://auth.mcpgateway.test/signin-entra`, dynamic registration and the
backend return. No raw browser redirects or protected records were inspected.

The first Python listener timed out before a valid callback and made no
tool request. At the user's request a fresh sign-in followed another TLS
check. The user confirmed **Minimal**. The CPython 3.14.6 client verified
the original `http://127.0.0.1:38081/return`, issuer and state, redeemed
the code with S256 and checked that the complete list was exactly
`cf__docs`, `cf__search` and `cf__whoami`. One read-only `cf__whoami`
call succeeded. No account data or tool output was recorded.

After teardown, the temporary names no longer resolved, the staged leaf
no longer passed macOS trust checks and the three listeners were closed.
Docker containers, volumes, images and build cache IDs matched their
original inventories. Both temporary profiles were discarded. Local
teardown leaves Cloudflare consent and registration under the user's control.

## Controlled verification on 2026-12-20

The temporary installation passed the Colima HTTPS smoke check on both
names. Separate projects with synthetic inputs passed offline validation
with the default lifetime and with `storageTtl` set to ten minutes. The
Mac integration tests simulated host and trust changes.

## Supervised verification on 2026-12-20

The user installed the two-name certificate and started the loopback relay.
Both names passed macOS TLS verification on port 443 and served the exact
staged leaf. Portal readiness returned HTTP 200. The independent CPython
3.14.6 client used MCP 2026-07-28. Entra sign-in through the shared return,
**Skip**, **Finish**, the original loopback return and code redemption
succeeded. The authenticated request returned an empty tool list.

On a fresh sign-in the user confirmed the intended personal account and
**Minimal**. Resource and issuer metadata matched the configured values
and advertised public registration, S256, response issuer support and
the requested scopes. The dynamic registration and OAuth exchange used
`https://auth.mcpkoskino.test/signin-backend`. The client verified the
exact filtered catalog and one successful `cf__whoami` call. The trial
also exposed a [misleading intermediate Link event](telemetry.md#interpret-the-signals).

### Refresh on 2026-12-20

The grant was established at 19:25 UTC. At 21:57 UTC, with the original
session and storage deadlines unchanged, the user completed a fresh Entra
login, **Keep** and **Finish**. The first list recorded one successful
refresh before successful backend discovery. The independent client
verified all three permitted tools. There was no new Cloudflare sign-in
or tool invocation. The provider's exact token lifetime remains unknown.

### Short grant on 2026-12-20

After teardown of the default project, a separate deployment with a
ten-minute `storageTtl` used the same permission limits. The independent
client received exactly the three allowed tools. After more than ten
minutes idle the same portal session received a successful empty list.
The portal recorded one token exchange and two successful authenticated
lists. The second list lost backend access without ending the portal session.

The user reconnected at 22:15 UTC. The client verified the same three tools.
From Connections the user disconnected `cloudflare/default` across all
clients. At 22:18 UTC the portal had recorded one successful disconnect
and one successful provider revocation request. The client verified an
empty list on the same session, more than seven minutes before the new
grant's storage deadline. Neither short-grant check invoked a tool.

The short trial's 1,796 structured portal events passed the credential
marker and property checks. Both disposable deployments were removed.
The local trial listeners closed and the Docker inventory returned to
its starting state. Local teardown does not delete provider registrations
or remove the independent Mac HTTPS installation.

## Verification on 2026-12-19

This older run used the former portal-specific callback.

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

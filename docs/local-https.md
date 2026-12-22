# Run the local HTTPS portal on macOS

The [synthetic example](../config/examples/local) serves one portal, `cloudflare-mcp`,
with no backends. Its canonical MCP resource is
`https://cloudflare-mcp.mcpgateway.test/mcp`. The issuer is
`https://cloudflare-mcp.mcpgateway.test/` and the Entra web callback is
`https://auth.mcpgateway.test/signin-entra`.
Register that exact Web redirect on the proxy app. The
[supervised trial on 2026-12-21](cloudflare.md#supervised-verification-on-2026-12-21)
verified both names and a read-only Cloudflare call. The synthetic smoke check below stops
before live sign-in. The portal and callback host share a TLS listener
and have separate browser cookies. The direct TLS Compose override sets
`TrustedProxies` to `[]` for validation, publication and startup. This
ignores forwarded host and scheme. [Omission](configuration.md#ingress)
would trust any peer that could reach the listener.
Backend OAuth uses [separate paths](interactive.md#shared-backend-return)
on `auth.mcpgateway.test`. With backend assignments,
`scripts/local_https.py validate` prints the common address and the exact
fallback for an explicit issuer, without registering a client or contacting
the provider. For an omitted issuer determine the fallback from the exact
discovered issuer. Select the address matching the validated issuer metadata. Before upgrading
an existing stack, read the [registration cutover](grant-storage.md#registration-cutover).
The API requests use `api://<API-app-guid>/mcp.access`. Keep the HTTPS resource
in both the MCP authorization and token requests.

Use the default Colima profile with Docker, Compose supporting `!override`,
Python 3.9+, OpenSSL with `req -addext`, OpenSSH and curl. Run the commands
from the repository root as the Mac user who owns Colima. No host .NET SDK
or live account is needed for the Compose checks.

## Select the installation

Run `scripts/local_https.py home` to print the selected installation directory.
Examples below show fresh paths. A sole `~/.mcpkoskino` installation stays there,
including the older `atlassian-mcp-live/` migration source. When both roots exist,
export `MCPGATEWAY_HOME_DIR` with the intended absolute path. Read the
[rename guide](rename.md) before upgrading. Keep the same settings for teardown.

## Change the local addresses

Use this procedure for the former `atlassian-mcp.mcpkoskino.test` portal,
`auth.mcpkoskino.test` callback or a single-name leaf. It is separate from
the [application rename](rename.md). **Never use down, remove containers,
renew volumes or run new-project on a retained project.** Do each step
separately. Stop on failure or uncertainty. Keep production domains
configured independently in the host, with their own routing and TLS.

This transition is for installations on the named-grant **Retention**
schema, before `UserChoices`. For earlier schemas, finish the required
[storage cutover](grant-storage.md#named-connection-cutover) and
[retention upgrade](grant-storage.md#mapping-changes) on the original
graph with the former-address host at `b48bf8e` before proceeding.
Already on both new addresses? Skip to [upgrade storage](#upgrade-storage-after-the-address-transition).
If a former-address primary already has `UserChoices` or later changes,
neither historical pin below can run against it. Stop and prepare a
compatible address migration for that schema. Never downgrade a primary.

### Prepare a compatible rollback

Before switching, retain the original graph, profile inventory, TLS,
mount selections and registration settings. Also prepare a **dual-cookie**
host for those addresses. Never downgrade to `93a95ff` or earlier
binaries once the new cookies have been issued. They hide live sessions
from [sign-out](rename.md#rollback-compatibility).

The address transition uses `186c91e`. Its rollback uses `b48bf8e`,
whose launcher, controlled provider and examples still use the former
addresses. Both are source revisions on this branch with identical host
source and build inputs. From the current repository root, prepare isolated
copies outside all mounts. Fresh setups need neither historical revision.

```zsh
umask 077
current="$(git rev-parse --show-toplevel)" || exit 1
transition=186c91e9e1774946ca69211e249ccf39047d264d
pin=b48bf8e1c4e476b2a43d6168b25f95146ab6db54
git diff --exit-code "$pin" "$transition" -- src Dockerfile global.json Directory.Build.props Directory.Packages.props || exit 1
cutover="$(mktemp -d "$HOME/mcpgateway-cutover.XXXXXX")" || exit 1
git clone --no-hardlinks --no-checkout . "$cutover" || exit 1
git -C "$cutover" checkout --detach "$transition" || exit 1
test "$(git -C "$cutover" rev-parse HEAD)" = "$transition" || exit 1
rollback="$(mktemp -d "$HOME/mcpgateway-rollback.XXXXXX")" || exit 1
git clone --no-hardlinks --no-checkout . "$rollback"
git -C "$rollback" checkout --detach "$pin"
test "$(git -C "$rollback" rev-parse HEAD)" = "$pin" || exit 1
docker --context colima build --target portal -t mcpgateway-rollback:b48bf8e "$rollback"
docker --context colima build --target controlled -t mcpgateway-rollback-controlled:b48bf8e "$rollback"
```

Record the absolute paths to `current`, `cutover` and `rollback` in
each shell. **Use `cd "$cutover"` in both shells for all address steps
below**, including drain, validation, publication, startup and integration,
except where rollback explicitly calls for `"$rollback"`. Keep using
these instructions from the current guide.

Keep both exact trees, dependencies and build cache available. The local
launchers rebuild from the selected tree. Use the controlled target only
for the synthetic project. Stop if the comparison differs, the revision
is unavailable or your installation has later schema or protection
changes. Prepare and independently rehearse a compatible build for that
version before proceeding. Never reset a primary to fit an older host.

### Identify and drain

Stop the foreground relay with Ctrl+C. Close ingress, stop automatic
restarts and drain every writer. In the original shell restore the
[installation selection](rename.md#https-profiles) and every path override.
The following example assumes default paths after choosing the installation.
Use the actual config, secret and TLS sources if overridden. Check the
controlled root separately if you used a [temporary installation](cloudflare.md#temporary-two-name-https)
such as `$HOME/.mcpgateway-https`. Keep a clean controlled shell for
controlled, staging and Mac integration commands. Keep all private
overrides in a separate private shell. Record the paths below for both.

```zsh
umask 077
installation="$(scripts/local_https.py home)" || exit 1
controlled="$installation"  # set to the independent HTTPS root if applicable
private="$installation/environments/local"
old="$controlled/atlassian-mcp"
new="$controlled/cloudflare-mcp"
docker --context colima compose ls -a
```

If `MCPGATEWAY_LOCAL_DIR` or its previous spelling is set, use its
actual value for `private`. Record the original private TLS directory
as `original_tls`. With shared TLS this is `"$old"`. For each installed
project set `profile` to `"$private"` or `"$old"`.
Match its ID, containers, read-only mounts and database volume with the
original inventory. Keep paths and IDs private. A missing project file,
both controlled directories present, an unexpected primary, or an unknown
volume requires investigation before proceeding. Never guess which to keep.

```zsh
project="$(cat "$profile/project")" || exit 1
docker --context colima ps -a --filter "label=com.docker.compose.project=$project"
docker --context colima inspect -f '{{range .Mounts}}{{println .Type .Name .Source .Destination}}{{end}}' "$project-postgres-1" "$project-portal-1"
docker --context colima exec -i "$project-postgres-1" psql -XAt -U postgres -v ON_ERROR_STOP=1 \
  -c 'SELECT max("MigrationId") FROM backend_auth."__EFMigrationsHistory"'
```

Require `20261220123622_Retention` before the address transition.
If the history differs or cannot be verified, stop before running a pinned host.

Run the matching drain for each existing stack. Skip absent stacks.
Keep PostgreSQL running. For a separate controlled root, use a clean shell
without private directory overrides for the controlled commands.

```zsh
scripts/local_https.py drain --deployment
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py drain --controlled
```

Confirm both tunnels and portal listeners have stopped. Take a consistent
protected database backup with keys and a filesystem backup of all profiles,
external mounts, project IDs, original leaf and trust marker **outside every
mount**. Keep the compatible rollback tree and original redirect settings.

### Stage and check both names

In a clean shell create a new, private staging area outside all mounts
and the checkout. Preserve its path until verification and rollback are
complete. In each shell use the same recorded `controlled`, `private`,
`old`, `new` and `stage` paths. `stage` only prepares a fresh synthetic fixture and a new leaf.
It refuses to overwrite a profile. Test this exact leaf without Mac trust.

```zsh
umask 077
stage="$(mktemp -d "$HOME/mcpgateway-stage.XXXXXX")" || exit 1
MCPGATEWAY_HOME_DIR="$stage" scripts/local_https.py stage
MCPGATEWAY_HOME_DIR="$stage" scripts/local_https.py up
MCPGATEWAY_HOME_DIR="$stage" tests/https/smoke.py --running
# Only this isolated synthetic project is disposable.
MCPGATEWAY_HOME_DIR="$stage" scripts/local_https.py down
```

Expect verified loopback HTTPS, both redirects through to the Entra
challenge and an empty catalog. If the original installation has Mac
integration, remove it **before moving anything**, with the original
project, certificate and fingerprint in place. Check that only its
tagged lines and its managed trust entry disappeared. Resolve a mismatched
marker by restoring the matching files before retrying. Unmarked entries
remain under their owner's control.

```zsh
MCPGATEWAY_HOME_DIR="$controlled" scripts/mac_client.py remove --previous
```

### Stage the complete graphs

For each profile copy the **whole** original config directory, including
empty subdirectories, to a different unused directory under `$stage`.
For example, with `source` set to the actual config mount and `kind`
set to `controlled` or `private`, run

```zsh
intended="$stage/$kind-intended"
test ! -e "$intended" && cp -pR "$source" "$intended"
cd "$intended/portals" || exit 1
test ! -e cloudflare-mcp.json && mv atlassian-mcp.json cloudflare-mcp.json
cd - || exit 1
```

If either destination existed, stop and inspect before continuing. In the
**copy** set `id` to `cloudflare-mcp`, replace the former portal host in
`hosts` with `cloudflare-mcp.mcpgateway.test`, set `origin` to
`https://cloudflare-mcp.mcpgateway.test` and set `callbackOrigin` in
`defaults.json` to `https://auth.mcpgateway.test`. Update matching references,
including projected filenames, Routes and client endpoint settings. Keep
unrelated portals and aliases, policies, backend IDs and assignments, Entra
tenant and application IDs, API audience, Application ID URI and client
returns intact. Compare privately with the backup. Do not copy fixture
credentials, project IDs or example graphs over a retained installation.

**With a retained controlled project**, verify that `$new` is absent, including
symlinks. Move the entire folder on the same filesystem. Replace just the
TLS pair after preserving the originals. A mismatched trust marker blocks
startup and trust installation. Check each destination is free
before each move. This project will own Mac integration for the new leaf.

```zsh
test ! -e "$new" && test ! -L "$new" && mv "$old" "$new"
mv "$new/portal.crt" "$stage/original.crt"
mv "$new/portal.pfx" "$stage/original.pfx"
cp -p "$stage/cloudflare-mcp/portal.crt" "$stage/cloudflare-mcp/portal.pfx" "$new/"
tls_home="$controlled"
```

**With only a retained private project**, skip the move above. Set
`tls_home="$stage"` instead. Keep this isolated installation and its
project file for Mac integration, even after its disposable stack stops.
Never use its project ID for the private database.

**In the private shell**, set the same `tls_home` and choose the
appropriate mount before validation. For shared TLS, use the moved
controlled folder. For a private-only installation without a separate
override, point directly at the staged leaf.

```zsh
export MCPGATEWAY_TLS_DIR="$tls_home/cloudflare-mcp"
```

For a **separate private TLS override**, use this block instead.
Keep the original external mount, back up its pair separately, then
copy the same tested leaf and bundle. Stop if that directory still has
a trust marker or overlaps either fixture. Resolve ownership first.

```zsh
export MCPGATEWAY_TLS_DIR="$original_tls"
mv "$original_tls/portal.crt" "$stage/private-original.crt"
mv "$original_tls/portal.pfx" "$stage/private-original.pfx"
cp -p "$tls_home/cloudflare-mcp/portal.crt" "$tls_home/cloudflare-mcp/portal.pfx" "$original_tls/"
```

If the previous TLS variable is in use, also set
`export MCPKOSKINO_TLS_DIR="$MCPGATEWAY_TLS_DIR"`. Keep these settings
for private publication, startup and drain. Keep the workload secret
outside service mounts and preserve signing and encryption keys.

### Publish each retained project

Follow [offline publication](grant-storage.md#publish-a-change) separately
on each original primary. Skip absent projects. Complete **all** offline
checks before starting either portal. For the private project first validate the
independently reviewed source with the original secret and new TLS mounts.
If using the legacy config override, temporarily supply the same value
under both spellings. For controlled validation use its own root and
`--source`. Record the corresponding `Graph` as `expected` in each
project's shell. Do not copy values from one to the other.

```zsh
# Private shell. Temporary assignments leave the actual mount unchanged.
MCPGATEWAY_CONFIG_DIR="$stage/private-intended" MCPKOSKINO_CONFIG_DIR="$stage/private-intended" scripts/local_https.py validate
# Controlled shell.
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py validate --controlled --source "$stage/controlled-intended"
```

With writers still stopped, set `source` to the actual mount (now
`$new/config` for controlled), and `kind` as above. Move the original
outside mounts, then install a separate copy. Use the same filesystem
and unused destinations. Do not merge directories. Verify the copy.

```zsh
mv "$source" "$stage/$kind-original"
cp -pR "$stage/$kind-intended" "$source"
diff -qr "$stage/$kind-intended" "$source"
```

For private publication run the [private commands](#change-an-existing-private-deployment)
with the original path overrides and the independent fingerprint. For
controlled publication use the following. Inspect the preview counts
before assigning its `Receipt` to `receipt`. Check the expected retirements
on the selected primary. Never reuse another project's receipt.

```zsh
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py cleanup-preview --controlled --expected "$expected"
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py cleanup-apply --controlled --expected "$expected" --receipt "$receipt"
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py cleanup-preview --controlled --expected "$expected"
```

After the second preview, check the primary for each retained project.
Set `profile="$new"` for controlled or `profile="$private"` for private.
For a graph rollback use `profile="$old"` for controlled instead.
Match the project and database volume with the original inventory.

```zsh
project="$(cat "$profile/project")" || exit 1
docker --context colima exec -i "$project-postgres-1" psql -XAt -U postgres -v ON_ERROR_STOP=1 \
  -c 'SELECT NOT pg_is_in_recovery() AND pending IS NULL AND accepted IS NOT NULL FROM backend_auth.deployment'
```

Confirm a single `t` from the [published-primary query](grant-storage.md#publish-a-change),
the same volume ID and key ring, and no outstanding retirements on every
primary before startup.

### Start one tunnel at a time

Port 18443 belongs to one launcher at a time. Leave the relay stopped
until the intended portal is the sole listener. If there is a retained
controlled project, run these checks first in the clean controlled shell.
For private-only migration, skip this block entirely.

```zsh
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py up
MCPGATEWAY_HOME_DIR="$controlled" tests/https/smoke.py --running
```

For controlled-only use, leave that portal running. If switching to
private, drain controlled first and confirm no listener remains.

```zsh
MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py drain --controlled
netstat -an -p tcp | grep -E '\.18443 +.*LISTEN'
```

Expect no output from the listener check. In the private shell, with
the recorded private overrides and selected TLS mount, run

```zsh
cmp "$MCPGATEWAY_TLS_DIR/portal.crt" "$tls_home/cloudflare-mcp/portal.crt"
scripts/local_https.py up --deployment
```

Confirm readiness and the same project, volume and mounts. Leave this
portal running for Mac integration. Do not start the controlled portal
again to install trust.

### Enable clients and roll back safely

Register `https://auth.mcpgateway.test/signin-entra` as a **Web** redirect
on the proxy application before live sign-in. Check [multi-authority
rules](interactive.md#shared-entra-return) if your graph differs. Check
[Cloudflare registration](cloudflare.md) against the issuer metadata and
the exact address from validation. Use `https://auth.mcpgateway.test/signin-backend`
only with advertised response issuer support. Otherwise use the exact
issuer-specific path. Verify the provider uses that return. The client's
own callback, such as `http://127.0.0.1:38081/return`, stays separate.

[Install and verify Mac integration](#enable-ordinary-mac-clients-on-port-443)
from the clean shell using the recorded `tls_home`. Update each MCP client URL and OAuth
resource to `https://cloudflare-mcp.mcpgateway.test/mcp`. Rediscover issuer
`https://cloudflare-mcp.mcpgateway.test/`. Restart sign-in and pending work,
register again for changed returns, reconnect invalidated grants and approve
each client explicitly. Check retained sessions, logout and tool access
on unchanged bindings. Require a [supervised list and read-only call](cloudflare.md#run-with-a-temporary-local-profile)
before claiming live verification. Retire obsolete redirects only after
checking every dependent deployment and the rollback plan.

Finish this stage before [upgrading storage](#upgrade-storage-after-the-address-transition).
Use the following reversal procedure only while **both** historical
hosts are still compatible with the target database.

### Revert the graph without downgrading the host

On interruption, leave ingress closed. Restore missing files from matching
backups without overwriting conflicts. Finish any pending publication for
its exact target first. Stop the relay, drain all writers and remove the
new scoped integration with
`MCPGATEWAY_HOME_DIR="$tls_home" scripts/mac_client.py remove` while its
leaf, marker and project are still in place. Save the new graph and TLS
pair outside mounts. Reverse the
controlled directory move only when the original path is free. Copy each
`"$stage/$kind-original"` back into its empty mount location. Keep the
independent originals for validation. Restore the matching TLS pair,
directory overrides, project IDs
and registered addresses. Keep each original PostgreSQL primary, volume,
key ring and secrets. Never restore stale data or trust markers.

Use the [prepared tree](#prepare-a-compatible-rollback) with the original
addresses for validation, publication and startup. Check the recorded
projects and volume IDs again. Stop if the original leaf is expired or
does not cover both former names. Reissue a matching two-name leaf
before proceeding. Run each project's steps separately with ingress closed.

For private, in the original private shell change to `"$rollback"` with
the original overrides and run

```zsh
MCPGATEWAY_CONFIG_DIR="$stage/private-original" MCPKOSKINO_CONFIG_DIR="$stage/private-original" scripts/local_https.py validate
```

Set `expected` from this `Graph`. Repeat [private publication](#change-an-existing-private-deployment)
and the primary check. Do not reuse the cutover fingerprint.

For controlled, use a clean shell in `"$rollback"` with the original
`old` directory and the independently verified backup in
`"$stage/controlled-original"`. This tree lacks controlled maintenance
options. Use the same Compose files and the existing project directly.
Verify all paths and both copies of the graph before continuing.

```zsh
project="$(cat "$old/project")" || exit 1
controlled_maintenance() {
  LOCAL_UID="$(id -u)" MCPGATEWAY_LOCAL_DIR="$old" \
    MCPGATEWAY_SECRET_DIR="$old" MCPGATEWAY_TLS_DIR="$old" \
    docker --context colima compose -p "$project" -f compose.yaml \
      -f compose.https.yaml -f tests/https/controlled.yaml \
      run --build --rm --no-deps -T portal "$@"
}
MCPGATEWAY_CONFIG_DIR="$stage/controlled-original" controlled_maintenance --validate
# Set expected from this Graph. Inspect the preview before assigning receipt.
export MCPGATEWAY_CONFIG_DIR="$old/config"
controlled_maintenance --cleanup-preview "$expected"
controlled_maintenance --cleanup-apply "$expected" "$receipt"
controlled_maintenance --cleanup-preview "$expected"
unset MCPGATEWAY_CONFIG_DIR
```

Repeat the [primary check](#publish-each-retained-project) for each
project. Only after every check passes, repeat [startup](#start-one-tunnel-at-a-time)
from `"$rollback"` with the original mounts and names. Skip absent
projects. For a controlled project run the `up` and smoke commands there,
then use **`"$cutover"`** for `MCPGATEWAY_HOME_DIR="$controlled" scripts/local_https.py drain --controlled`
if switching to private. For private, verify the mounted TLS pair against
the original backup instead of comparing it with the new leaf. Start
`scripts/local_https.py up --deployment` from `"$rollback"`. Reinstall
only the original scoped integration with the original leaf's owner
from the compatible tree. Check the original portal and callback host
using their restored names. Verify [logout on unchanged
portals](rename.md#rollback-compatibility). Require fresh authorization
for changed bindings. Check that obsolete tokens and handoffs stay invalid
after rollback, even when the previous address is reachable again.

### Upgrade storage after the address transition

For each retained project separately, keep the complete published graph,
paths, project ID, primary, TLS and protection keys from the working
new-address deployment. Close ingress, stop the relay and drain all
writers using the installed launcher. Fence both historical trees before
starting the current host. From this point, **never run either historical
host or its maintenance commands against the upgraded primary**.

For a retained pre-replacement graph, use the compatible M15d source
at `8711cea` for this storage step. Keep the graph unchanged. Repeat the [primary check](#publish-each-retained-project)
and [start one tunnel at a time](#start-one-tunnel-at-a-time) with this
source, the same mounted graph and no other replicas. The first startup
applies [UserChoices](grant-storage.md#upgrade-for-user-managed-connections).
Before reopening ingress, verify readiness, unchanged mounts and a single
`t` from the following check on the recorded project.

```zsh
docker --context colima exec -i "$project-postgres-1" psql -XAt -U postgres -v ON_ERROR_STOP=1 \
  -c "SELECT EXISTS (SELECT FROM backend_auth.\"__EFMigrationsHistory\" WHERE \"MigrationId\" = '20261221184542_UserChoices')"
```

Verify existing approvals and tool visibility before any further changes.
Drain the compatible host before returning to the current source.
[Reauthor the graph](configuration.md#reauthor-an-existing-graph) in a
separate directory. Do not mount the old layout on the current host.
For later graph changes or reversals use [offline publication](grant-storage.md#publish-a-change)
with compatible current binaries. Old approvals cannot be restored by
reintroducing a mapping.

## Test without changing Mac trust or DNS

Start Colima with `colima start` if needed. Leave port 18443 free. For a
disposable verification, run these before starting a persistent local project.

```sh
python3 tests/https/mac_client_test.py
tests/https/smoke.py
```

The first command exercises host-file ownership on a temporary file and
simulates the keychain commands. The second runs two complete setup and
teardown cycles in a temporary private directory outside the checkout.
It validates the graph, checks published ports and the actual Mac listener,
and verifies TLS using the generated leaf, both canonical hostnames and SNI.
It checks readiness, the MCP challenge, both resource metadata paths, issuer
discovery, Host, Origin and forwarding handling, both browser handoffs
up to the Entra redirect and an empty `tools/list` with a signed synthetic JWT. It checks logs and Git for
credential markers. For the ordinary direct-only stack, run `tests/compose-smoke.sh`.

For a reusable controlled portal, run

```sh
scripts/local_https.py up
tests/https/smoke.py --running
installation="$(scripts/local_https.py home)" || exit 1
host=cloudflare-mcp.mcpgateway.test
curl -q --noproxy '*' --cacert "$installation/cloudflare-mcp/portal.crt" \
  --connect-to "$host:443:127.0.0.1:18443" -fsS "https://$host/health/ready"
```

Expect `MCPGateway ready`. The private folder `~/.mcpgateway/cloudflare-mcp`
holds a copy of the synthetic configuration, separate 30-day TLS, signing,
encryption and provider keys, disposable secrets and a random Compose project ID.
Rerunning `up` reuses these files and reestablishes the tunnel. Keep the folder
private. Only the provider's public verification certificate enters the container.
No Docker port is published. A dedicated SSH connection through Colima binds
only `127.0.0.1:18443` and forwards encrypted traffic to Kestrel. This avoids
wildcard listeners on versions of Lima that forward guest loopback publishes
to every Mac interface. Do not put `:18443` in the portal URL.

This profile uses [controlled metadata](../tests/https/ControlledMetadata.cs)
in a separate Docker build target. Do not follow the redirect to Microsoft.
The fixture has no real registration. The [solution tests](../README.md#verify-from-source)
use a controlled provider to complete the browser flow, including callback,
authorization code redemption and authenticated listing.

## Enable ordinary Mac clients on port 443

This optional installation requires local authorization and `socat`.
Start **one** intended portal on 18443. Leave it running. For a fresh
controlled setup use the [controlled startup](#test-without-changing-mac-trust-or-dns).
For a fresh private deployment use the [private startup](#save-credentials-and-run).
In either case set `tls_home="$(scripts/local_https.py home)"` for the default
leaf, or use the installation root that owns the staged leaf.
For a retained migration keep the [selected leaf owner's root](#stage-the-complete-graphs)
as `tls_home` in the clean shell, even when the private project is serving.
Do not start a second portal. If you already installed the leaf for a
temporary trial, skip installation. Ensure nothing owns port 443 and keep
the relay in the foreground.

```sh
MCPGATEWAY_HOME_DIR="$tls_home" scripts/mac_client.py install
sudo "$(command -v socat)" "TCP4-LISTEN:443,bind=127.0.0.1,reuseaddr,fork,su=$(id -un)" TCP4:127.0.0.1:18443
```

For each name the installer reuses a matching loopback mapping or appends a
project-tagged line to `/etc/hosts`. It checks both names for conflicts first.
It trusts just the two-name self-signed non-CA TLS leaf for SSL in the user's login
keychain. Approve only that certificate. The relay binds IPv4 loopback and
passes TLS through to Kestrel. Stop it with **Ctrl+C** before stopping the
portal. Do not leave a relay pointing at an unused local port.

In a second terminal, check the exact name and actual bindings.

```sh
dscacheutil -q host -a name cloudflare-mcp.mcpgateway.test
dscacheutil -q host -a name auth.mcpgateway.test
netstat -an -p tcp | grep -E '\.(443|18443) +.*LISTEN'
CURL_SSL_BACKEND=SecureTransport /usr/bin/curl -q --noproxy '*' -fsS \
  https://cloudflare-mcp.mcpgateway.test/health/ready
CURL_SSL_BACKEND=SecureTransport /usr/bin/curl -q --noproxy '*' -sS -o /dev/null -w '%{http_code}\n' \
  https://auth.mcpgateway.test/health/ready
```

Expect `127.0.0.1` for both names, both listeners only on that address, and `MCPGateway ready`.
Expect verified TLS and HTTP 404 on the callback host, which serves no probes.
Clients with their own trust stores may need the public `portal.crt` explicitly.
For LibreSSL curl, use `--cacert "$tls_home/cloudflare-mcp/portal.crt"`.
Keep certificate checks enabled. Exclude both test names from any outbound proxy.

## Stop, undo and renew

Stop the foreground relay first. For a retained project, use the
[matching drain](#identify-and-drain) only. For a disposable controlled
stack, run `scripts/local_https.py down` in the same installation to close
this project's SSH tunnel and remove its containers, local image and disposable
database volumes. Generated files and any Mac integration remain available
for the next `up`. No shared Colima or Docker service needs restarting.

To undo Mac integration, run
`MCPGATEWAY_HOME_DIR="$tls_home" scripts/mac_client.py remove` with the
same installation root as for setup, before moving any
files. This removes only the exact tagged lines and the recorded SHA-256
certificate from the login keychain with its trust entry. Existing matching
hosts entries stay in place. The installer records the fingerprint before
requesting trust. If setup is interrupted, run the same removal command.
It checks whether that certificate reached the keychain before deleting it.
Retry installation after cleanup. Keep the original certificate
and marker until removal succeeds. For retained installations renew just
the [staged TLS pair](#stage-and-check-both-names) after scoped removal.
To renew or discard a disposable fixture, stop
both profiles, remove Mac integration and move the private synthetic folder
aside. The next `up` creates fresh files. Repeat installation for the new leaf.

## Private local environment

The normal image uses one environment at `~/.mcpgateway/environments/local/`.
Multiple portals can reference one policy and share backend definitions here.
Keep the directory private and outside the checkout. The managed TLS leaf
remains in `~/.mcpgateway/cloudflare-mcp/` so existing Mac trust and cleanup
continue to work. Only its `portal.pfx` is shared with the normal container.

### Move an older profile

For an old-format profile run this historical move from the compatible
revision `8711cea`, retaining its original inputs. The current launcher
only updates credential references in the current layout. It cannot
convert a legacy graph.

Stop the relay, drain writers with the original project and back up the
installation as [above](#identify-and-drain). Leave the database container
and volume intact. With no per-directory overrides, run

```zsh
scripts/local_https.py migrate
```

This moves `atlassian-mcp-live/` under the selected installation (including
`~/.mcpkoskino/`) on the same filesystem,
keeps the original graph in the private sibling `local.config-before-migration/`,
renames `secrets/proxy_secret` to `secrets/entra_proxy_secret` if present
and updates the corresponding secret references. It verifies the graph and
file inventory without displaying values. A completed move can be rerun.
The script refuses conflicting destinations, backups, links or proxy files.
It preserves the old addresses. Continue with the [local address cutover](#change-the-local-addresses)
before using that profile.

For a new installation, create the private graph directly under `config/`.
Use the [graph layout](configuration.md#file-layout), including
`defaults.json`, `entra/`, `clients/`, `policies/`, `portals/` and `backends/`. An empty
`backends/` directory and `"backends": []` are valid. Set
`"callbackOrigin": "https://auth.mcpgateway.test"` at the top level of
`defaults.json`. In the portal file, configure the local origin, `oauth: true` and
references to [client registrations](client-verification.md#prepare-a-live-run),
policies and Entra registration. Configure authorized callers in policies.
Set the API GUID, delegated `mcp.access` and Entra proxy registration with
`"clientSecretFile": "entra_proxy_secret"` in `entra/local.json`.
The controlled example retains its own `proxy_secret` name.

### Save credentials and run

From the checkout in an interactive zsh terminal, run **one command at a time**.
Paste only the value when prompted, then press Return. Input stays hidden
and out of shell history. Skip any command whose file already exists.

```zsh
scripts/local_https.py save-proxy
```

This saves the web application's secret in `secrets/entra_proxy_secret`.
For a headless client test only, save the separate workload application's
secret in `client-secrets/entra_test_workload_secret` with

```zsh
scripts/local_https.py save-workload
```

Each command creates a private file exclusively. A retry after interruption
cannot replace an existing value. To rotate a secret, stop the project, move
the original into private storage outside all mounts and rerun its command.
Never paste credentials into command lines, environment variables or chat.
Only the client reads the workload file. The portal runs without it.

Keep the development TLS files from the controlled setup. On a fresh Mac,
run the controlled setup once and stop it before using the same port.
For an approved tenant run, execute each step after the preceding one succeeds.

```zsh
scripts/local_https.py prepare
scripts/local_https.py validate
scripts/local_https.py up --deployment
```

`prepare` generates missing local `postgres_password`, the matching
`oauth_database` connection string and distinct 30-day `oauth_signing.pfx`
and `oauth_encryption.pfx` files under `secrets/`. It leaves both Entra
files and existing database and OAuth files intact. If only a database
string remains, restore its corresponding password before retrying.
`validate` uses the normal image and read-only mounts without starting
dependencies or the portal listener. `up --deployment` starts the
separate Compose project and checks readiness and validation before
opening the SSH tunnel. Use the same curl check and optional relay above.
A healthy local portal does not establish live client compatibility.

For a **disposable** database only, stop the relay first, then run

```zsh
scripts/local_https.py down --deployment
```

This closes the private tunnel, removes this project's containers and
discards its local database. It leaves the host files and Mac trust intact.
Repeat validation and startup after configuration, path or credential changes.
Use the same overrides during teardown as during startup.

### Change an existing private deployment

To retain the database across a change to protected bindings, follow
[publication](grant-storage.md#publish-a-change). Stop the relay. Obtain
`expected` from `scripts/local_https.py validate` against the complete,
independently checked source. Use the existing project and verify the
intended deployment mounts before continuing. Run each step separately.

```zsh
scripts/local_https.py drain --deployment
scripts/local_https.py cleanup-preview --deployment --expected "$expected"
# Check counts and set receipt from the preview before continuing.
scripts/local_https.py cleanup-apply --deployment --expected "$expected" --receipt "$receipt"
scripts/local_https.py cleanup-preview --deployment --expected "$expected"
```

Drain closes the tunnel and stops the portal while preserving PostgreSQL
and its volume. The cleanup commands run a one-off portal without starting
dependencies or publishing ports. Keep the project isolated if any step
fails and use the [recovery instructions](grant-storage.md#publish-a-change).
End maintenance here. With the actual private project directory as
`profile`, run the [primary check](#publish-each-retained-project).
For an address change return to that procedure and finish every project's
offline checks. For an independent private update only, after the primary
check succeeds and port 18443 is free, run `scripts/local_https.py up --deployment`.

### Host path overrides

The launcher supplies these **host sources** to [Compose](../compose.https.yaml).
Per-directory settings win over defaults derived from the environment root.
Use absolute paths accessible to Colima. Keep the configuration and credential
directories separate, without symlink aliases or enclosing one another.
Select just the graph folder, never an environment root. The launcher
checks filesystem identity and rejects client-only directories and workload
files anywhere within a graph, including those from another environment.
Use the launcher for these checks before Compose creates any mounts.

| Variable | Default | Use |
|---|---|---|
| `MCPGATEWAY_LOCAL_DIR` | `$HOME/.mcpgateway/environments/local` | Project ID, SSH tunnel, `client-secrets/` and defaults below |
| `MCPGATEWAY_CONFIG_DIR` | `$MCPGATEWAY_LOCAL_DIR/config` | Entire graph, read-only at `/app/config` |
| `MCPGATEWAY_SECRET_DIR` | `$MCPGATEWAY_LOCAL_DIR/secrets` | Selected files only at `/run/secrets` in each service |
| `MCPGATEWAY_TLS_DIR` | `$HOME/.mcpgateway/cloudflare-mcp` | Two-name leaf and matching bundle. Only the bundle is mounted. |

If a database connection or password already exists in the selected or default
secret directory, the launcher expects the original `project` file. Restore a
missing ID before any upgrade. Private operations, including teardown, refuse
a controlled project ID even with explicit paths and both installation roots.

For a **fresh separate project only**, with a second graph and existing
credential mounts, run `new-project` once to choose a new disposable database.
This writes a new project ID and leaves the mounted files unchanged. Skip
that command for any existing project.

```zsh
installation="$(scripts/local_https.py home)" || exit 1
export MCPGATEWAY_LOCAL_DIR="$installation/environments/sandbox"
export MCPGATEWAY_CONFIG_DIR="$MCPGATEWAY_LOCAL_DIR/graph-v2"
export MCPGATEWAY_SECRET_DIR="$MCPGATEWAY_LOCAL_DIR/server-files"
scripts/local_https.py new-project
scripts/local_https.py validate
```

The launcher also supplies the Mac UID and project ID. The controlled
`up` and `down` use their own files. PostgreSQL gets only its password.
Interactive backend grants use the existing database mount. To introduce a new backend or proxy
credential, add the named file to the Compose top-level secrets and the
portal's explicit list. For example, append `- search_token` to
`services.portal.secrets` in [compose.deployment.yaml](../compose.deployment.yaml) and add this entry under
its top-level `secrets` mapping to retain the selected host source.

```yaml
  search_token:
    file: ${MCPGATEWAY_SECRET_DIR:-${MCPGATEWAY_LOCAL_DIR:?}/secrets}/search_token
```

The launcher merges `compose.yaml` and `compose.https.yaml` with
`compose.deployment.yaml` for the normal project only. The controlled
fixture uses `tests/https/controlled.yaml` as its third file. Never mount
a parent directory to pick up more files. For application-side path selection see [configuration](configuration.md#validate-a-deployment).

### Recovery and verification

On a conflict, keep both profiles and the original graph backup private.
Move unrelated destinations aside before retrying. For an interrupted move,
find the root containing the original secrets (legacy before the final
rename, environment after). With both projects stopped, move that root
back to the legacy name if needed and free. Move any revised `config/` aside
and restore the backup as `config/` if the backup exists. Reverse the
proxy rename only if the legacy file previously existed and its name is
free. Resolve any divergent credentials privately. Never merge by overwriting.
Then rerun migration. Preserve the controlled folder and its trust markers.

Run these disposable checks before starting a persistent stack. The last
uses Ruby's YAML library to exercise the documented OpenShift mounts in
the ordinary image with isolated synthetic credentials. It drains the
synthetic deployment and [publishes](grant-storage.md#publish-a-change)
the empty catalog offline before starting with the projected files.
Using a different graph on the same primary without publication can
prevent startup before the liveness probe is available.

```sh
python3 tests/https/profile_test.py
python3 tests/https/deployment_smoke.py
```

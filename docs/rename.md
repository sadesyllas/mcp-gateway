# Upgrade to MCPGateway

This historical procedure applies only to compatible releases with the
original graph. For the current host, follow the [v1 installation guide](configuration.md#first-installation-and-redeployment).
There is no upgrade from this earlier deployment to v1.

For **existing local HTTPS profiles** follow the [address cutover](local-https.md#change-the-local-addresses)
before startup. The following product-only upgrade describes unchanged
origins. It does not migrate DNS, registrations or trust.

This rename applies to the version with shared Entra and backend returns
(M11d). It changes the solution to `MCPGateway.slnx`, the application and
assembly prefix to `MCPGateway` and the default Compose name to `mcp-gateway`.
Keep the checkout wherever it is. You can rename its top folder later.

## Preserve an existing installation

1. Record your installation path, Compose project, mounts and PostgreSQL volume
   before changing the checkout. Use `docker compose ls -a` and the private
   `project` files. Take a consistent backup with the original keys.
   Drain traffic and stop old application writers. For Compose, stop just
   the portal with `docker compose -p "$project" stop portal` using the
   recorded project name. Leave PostgreSQL and its container in place.
   **Never use down, remove containers or renew anonymous volumes to upgrade.**
   The local PostgreSQL image uses an anonymous volume. Removing the
   container breaks the association even if the data still exists.
2. Keep the existing graph, secrets, TLS and trust markers, Entra tenant and
   application IDs, Application ID URIs, client registrations, resources,
   hostnames and exact redirects. For a change to the former
   `mcpkoskino.test` addresses use the separate procedure above.
   Preserve existing OpenShift Secret, ConfigMap, Vault and mount references.
   The new names in the [example](openshift-mounts.yaml) are for fresh installs.
3. Validate with the [local launcher](local-https.md#select-the-installation)
   or [host](configuration.md#validate-a-deployment). Start one renamed
   replica with the original PostgreSQL primary, signing and encryption
   certificates. Verify readiness, a still-valid session and an approved
   backend before scaling out. If anything is missing, stop and check the
   selected installation, project, mounts, volume and keys. Roll back only
   to a host compatible with both cookie generations and the current schema.
   See [rollback compatibility](#rollback-compatibility). Do not initialize a replacement database or restore a stale
   backup as a shortcut. See [restore precautions](grant-storage.md).
4. Update health text checks to `MCPGateway live` and `MCPGateway ready`.
   Update client display checks and [telemetry](telemetry.md) filters.
   Existing client aliases can stay in place. New dynamic registrations
   send `MCPGateway` as the display name. Compatible registrations are reused.

The internal Data Protection application discriminator remains `MCPKoskino`
to keep protected records usable across replicas. New session cookies use
`__Host-mcpgateway.`. On unchanged origins the previous `__Host-koskino.`
prefix still identifies a session for logout after fresh authentication.
Both use the same portal, resource, registration, identity, subject,
revision and expiry checks. Duplicate copies offer one sign-out action.
Successful logout expires the submitted copies and revokes that session. Protection
purposes, key ring, default schema, `backend_auth` and both EF migration
histories stay in place. No database reset, permission changes, new lifetime
or reconnect is part of this rename. The earlier
[registration cutover](grant-storage.md#registration-cutover) and the later
[named connection cutover](grant-storage.md#named-connection-cutover)
have separate upgrade requirements. When upgrading directly to this version,
perform that offline cutover before reopening traffic.

## Rollback compatibility

Reverting a graph is separate from downgrading the host. Revision
`93a95ff` and earlier hosts cannot offer sign-out for a session issued
under `__Host-mcpgateway.` even while its access token still works. Never
mix these hosts with writers issuing the new cookies or return traffic to
them after cutover. On an unchanged origin, verify both generations with
fresh authentication at Connections. Sign out a disposable session of
each generation, check that each token stops working across replicas and
that unrelated sessions continue working.

For this specific local address transition, [prepare the compatible
rollback tree](local-https.md#prepare-a-compatible-rollback) before
switching. It retains the dual-prefix host and restores the original
launcher and fixture addresses. This pin does not authorize rolling
back later migrations, grant ownership or protection changes.

## HTTPS profiles

Run `scripts/local_https.py home`. An explicit absolute `MCPGATEWAY_HOME_DIR`
selects the installation. Otherwise a sole `~/.mcpkoskino` is reused for
both private and controlled profiles. Fresh installs use `~/.mcpgateway`.
If both roots exist, choose one explicitly before making changes.
For an independent private deployment you can instead supply both
`MCPGATEWAY_LOCAL_DIR` and `MCPGATEWAY_TLS_DIR`. The launcher checks the
installation selected by the effective private paths for conflicting
controlled folders. A conflict confined to the other default root does
not block that selection. Never mix sources from both installations.

The launcher accepts the previous `MCPKOSKINO_` prefix for the
[host paths](local-https.md#host-path-overrides). Each directory setting
wins over the default derived from its parent. If both spellings of a
setting are present they must agree. Empty paths fail. Keep the same
overrides for validation, startup and teardown. Use the launcher for these
checks. Raw Compose mount expressions prefer new, then old, then default.

Keep the stored `mcpkoskino-local-…` project IDs, even after moving the
checkout. New projects use `mcpgateway-local-…`. Never reconstruct an ID
from a folder name. If the project file is missing, restore the original.
The launcher checks the effective and default database mounts before it
creates an ID and refuses collisions with the controlled project. Only a
[deliberately new trial](local-https.md#host-path-overrides) using existing
database credentials needs the one-time `scripts/local_https.py new-project`
command. Never use it to recover a missing ID.

Use `scripts/local_https.py validate` then `scripts/local_https.py up --deployment`
for the private profile, or `scripts/local_https.py up` for the controlled one.
Run one profile at a time on port 18443. On unchanged origins keep the existing
trust, keys and credentials. The migration command
is only for [older private profiles](local-https.md#move-an-older-profile).
Only discard a disposable stack with the corresponding
[scoped teardown](local-https.md#stop-undo-and-renew).

## Direct Compose stack

Use `scripts/compose.py` from the [quick start](../README.md#start-with-docker-compose).
For an upgrade keep the existing password, search credential and port.
The launcher accepts either prefix for `POSTGRES_PASSWORD`, `SEARCH_TOKEN`
and `PORT`. Conflicting values stop it before Compose runs. Export settings
in the shell. The browser test separately prefers `MCPGATEWAY_BROWSER_CHANNEL`,
then `MCPKOSKINO_BROWSER_CHANNEL`, then `chrome`.

Select an existing stack with its recorded project name, especially after
moving the checkout. Check its configuration path and volume first.

```sh
docker compose ls -a
export COMPOSE_PROJECT_NAME="$project"
scripts/compose.py ps -a
scripts/compose.py up --build --wait
scripts/compose.py exec -T portal dotnet MCPGateway.Portal.Host.dll --validate
```

An explicit project name wins. Otherwise the launcher reuses a single project
whose Compose labels point to this exact `compose.yaml`. A conflicting
`mcp-koskino`, `mcp-gateway` or possible moved stack requires explicit
selection. A fresh stack defaults to `mcp-gateway`.

If a direct project has multiple Compose files, set `COMPOSE_PROJECT_NAME`
explicitly for every command, including validation and teardown. Keep the
original `compose.override.yaml` alongside `compose.yaml` when moving the
checkout. Compose loads its standard override automatically. For custom
files, repeat the complete list in order, for example
`scripts/compose.py -f compose.yaml -f custom.yaml ps`. Use the same
prefix with `up`, `exec` and `down`. The two known HTTPS configurations
use the separate local launcher and their own project files.

For raw Docker commands
use the current variable names and `docker compose -p "$project"` every
time. Raw commands skip the launcher's project and alias checks.
For disposal only, run `scripts/compose.py down --volumes --rmi local`
with the same selection.

The [dated client evidence](client-verification.md) reports names seen by
earlier binaries. Other legacy spellings in active files are the
historical addresses, the optional Atlassian documentation URL, the
compatibility identifiers above, their tests and upgrade instructions.
A sole previous controlled folder remains the default private TLS
source until the move. The private launcher still requires a valid new
leaf and graph. The old controlled project itself supports drain and
explicit integration removal only. Its presence prevents automatic
creation of a parallel controlled project. Both folders together require
manual resolution. Explicit TLS overrides must pass the same leaf checks.

## Local address verification

The controlled rehearsal started the M15 release at `93a95ff` with an
isolated synthetic profile. After a Connections request initialized the key
ring, the test drained the old project, staged a fresh leaf, moved the
controlled directory, validated the intended source and published the
renamed graph offline. The stored project ID, PostgreSQL volume, key IDs
and a probe row survived restart. Both HTTPS names, discovery, the Entra
challenge and a direct empty catalog passed. The two-replica solution
tests cover old-session logout, obsolete handoffs, rollback, access on
unchanged mappings and fresh approval. Mac trust and host-file operations
were simulated in these tests. A [separate supervised trial](cloudflare.md#supervised-verification-on-2026-12-21)
verified both trusted names, the provider returns and one read-only call.

The rollback rehearsal used the dual-prefix source at `b48bf8e`. It
covered two retained projects and a private-only installation, each with
a separate private TLS mount. For both directions, all primary checks
passed before startup. One loopback tunnel at a time served the expected
names. Project IDs, volumes and probe rows survived. The simulated Mac
installation used the moved controlled project for the first case and
the staged fixture for the second. The two-replica regression also
verified sign-out for both cookie generations on an unchanged portal
while the restored portal rejected retired tokens and handoffs.

## Verification

The controlled upgrade used the M11d build from `a798d4e` with synthetic
Entra and OAuth providers on disposable PostgreSQL. The test stopped the
old hosts and started two MCPGateway replicas against the same primary,
graph and certificate files. It compared both migration histories,
the key ring, protected grants and permissions, registrations,
interactions, authorizations and tokens across startup. All matched.
The previously approved client called a tool and refreshed once with the
original deadline. Another client remained excluded. The old session
cookie allowed logout after fresh sign-in. Logout and client revocation
invalidated references across replicas.

A separate run resumed a pending shared Entra return and a backend callback
created by the old hosts. Wrong-browser requests and replays failed.
The backend exchanged the code once and reused the saved registration.
These checks used controlled providers. Live sign-in remains a separate
[client verification](client-verification.md) step.

For local regression checks, run the [Release suite](../README.md#verify-from-source),
`tests/compose-smoke.sh`, the [HTTPS checks](local-https.md) and
`python3 tests/https/deployment_smoke.py`. The latter starts with a
legacy project ID and directory variables, writes a disposable SQL row
and verifies the same row after restarting through the current variables.

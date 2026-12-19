# Backend grant storage

An OAuth-enabled deployment uses the existing
`oauth_database` file and [protected PostgreSQL key ring](interactive.md#shared-state-and-rollout).
Keep the same portal secret mounts in Compose and OpenShift. Empty catalogs
and direct-only deployments need no additional secrets. The storage adapter
alone does not enable provider sign-in.

## Provision and migrate

Use one dedicated database on a writable PostgreSQL primary. Keep application
and primary clocks synchronized. In deployment require authenticated TLS
(`SSL Mode=VerifyFull` with the primary's DNS name and trusted CA), restrict
network and database access to the portal and administrators, and encrypt
disks and backups. Never send reads to a lagging replica. The disposable
Compose network and synthetic credentials are for local testing only.

Run [validation](configuration.md#validate-a-deployment), drain older replicas,
then start one new replica before scaling out. The existing OAuth migration
and key ring remain in the default schema. The separate
[grant migrations](../src/Libraries/MCPKoskino.Grants/Migrations) run at
startup and keep their own history in `backend_auth`. The database login
needs schema creation and migration privileges during setup, and read and
write access to both sets of tables. Restrict other users' schema privileges.
Readiness checks the required tables. Inspect migration failures and
dependency telemetry before reopening traffic.

### Registration cutover

Before upgrading from portal-specific provider callbacks, close ingress,
drain all writers and fence old binaries. Start one new replica with the
complete graph. Migration `20261220010000_RegistrationBinding` clears
`backend_auth.grants` (including permissions and leases), `logins` and
`registrations`. Old records cannot prove which registration issued their
credentials. Check this migration in `backend_auth."__EFMigrationsHistory"`
and verify those three tables are empty before opening traffic. Pending
wizard work loses its mapping revision. Users must reconnect and consent
again. OpenIddict sessions and the protected key ring survive. Never restore
old credential rows or mix readers. Roll back configuration only on a host
supporting the new registration format.

## Mapping changes

Before upgrading or changing the graph, validate the entire configuration,
stop traffic and drain **all** old writers. Start one replica with the new
graph and check readiness before starting peers with that exact graph.
Use a dedicated database for one complete graph. Never start a partial graph
or a different revision against the serving database, even for a test.
`--validate` does not publish changes.

On startup the portal reconciles `backend_auth.mappings` under a transaction
lock, including when a portal has no assignments. Each continuously present
assignment keeps a random revision keyed by a digest of portal, backend,
trust, effective prefix and tool policy. Removed or changed assignments lose
their revision. Rolling the configuration back or adding a mapping again
creates a fresh revision. Other portals keep their own approvals.

A separate row with an ID starting with `portal:` tracks the ordered
assignment list for each portal, including empty lists. Adding, removing
or reordering entries retires this row and invalidates the portal's
outstanding browser forms, direct requests, login attempts and paging
cursors. Restoring the previous order cannot revive them. Approvals for
unchanged assignments survive. Restart login and relist tools after cutover.

The first upgrade from client-only permissions requires fresh consent for
each client. Usable provider grants keep their existing deadlines. A prefix
or tool access change also requires approval again. No provider token is
available to that client until it approves. Changing trust or credential
ownership may instead require a full reconnect.

Roll back configuration only on a mapping-aware host with the current
database. Fence older binaries from the database, since they cannot enforce
these permissions.

### Disable the last interactive portal

Direct-only startup never opens the OAuth database. Before removing the last
`oauth` block or detaching the primary, retire the portal revisions offline.
An empty assignment list alone still allows pending Entra returns to resume
if the old graph is restored quickly.

1. Close ingress, drain all replicas and prevent automatic restarts. Start
   one isolated replica with the complete graph, **empty assignments on
   every portal**, interactive login still enabled and the same primary.
   Check readiness. Stop it and keep every writer stopped.
2. Run [detach-interactive.sql](../scripts/detach-interactive.sql) on that
   writable primary. For example, with the correct database and credentials
   selected through a protected PostgreSQL service profile, run
   `psql -X -v ON_ERROR_STOP=1 -f scripts/detach-interactive.sql`.
   Require successful exit and `detached = t`. On error keep traffic closed
   and check that all assignments were removed on the intended primary.
3. Deploy the direct-only graph. If reattaching, start one replica first
   with the authoritative primary and confirm readiness before reopening.

The script refuses remaining assignments and removes only portal revisions.
Running it again while drained is safe. Old returns, handoffs, forms and
cursors lose their binding even if unexpired. Fresh revisions are allocated
on reattachment. Sessions and protected keys are preserved. Removing the last assignment
for a backend retires its registration and requires reconnecting. Revoke
sessions separately if needed.

For direct-only deployments with shared cursor keys, allow two minutes
after draining to expire outstanding cursors before restoring earlier rules.
Never roll back data to restore a mapping. Follow the recovery procedure
below after any possible loss of acknowledged changes.

## Lifecycle

`backend_auth.registrations` stores a protected client ID and generation per
backend ID, bound to configured trust, endpoints, OAuth client credentials
and the exact redirect. Portals and replicas share compatible registrations.
Separate backend IDs always use independent records. One stale discovery
cannot overwrite a newer generation. Replacing or losing a registration
invalidates pending logins and grants derived from it, even if a new client
has the same public ID. No refresh or revocation registers a new client.
On startup, removing the last interactive assignment or changing provider
trust retires the obsolete registration. Keep the mounted secret consistent
across replicas. Rotate it during a drained cutover and reconnect. A concurrent
first login may need to restart after registration completes. A failed
registration claim expires after one minute. No database lock spans the
provider request. Successful registrations survive grant cleanup and portal
logout. The offline recovery script clears them with the protected keys.
Review obsolete registrations at the provider when changing deployments.

For client-assisted calls, `backend_auth.continuations` stores only the digest
of a random handle, the expiry and a protected payload. Only the replica
that consumes the row may proceed. Restore invalidation clears these rows too.

Each delegated principal, portal and backend ID owns one opaque row in
`backend_auth.grants`. Separate protected fields hold credentials and client
approvals. Replacing the account or scopes starts a new generation and
invalidates other approvals. A transaction in `backend_auth.logins` lasts
at most ten minutes, bounded by the initiating caller's expiry and any
shorter remaining grant lifetime. A single-use receipt replaces its verifier
during provider exchange. Denial and provider failure retire that receipt.

A browser mutation can join one short PostgreSQL transaction spanning both
schemas. Withdrawal removes one client's approval, cancels its earlier
forms and deletes its pending replacements by an opaque prefix scoped to
that connection and client. A late provider reply cannot restore access.
Disconnect deletes the shared grant, approvals and pending logins
before attempting provider revocation outside the transaction. Sign-out
revokes the selected authorization and its tokens, cancels pending logins
and direct requests, and preserves independent grants. The OAuth
`Interactions` table holds a cancellation cutoff for at most one interaction
lifetime of authority. This fences forms even during discovery and first
login when no grant exists. A principal lock serializes changes with
sign-out. No provider request runs under this lock. The old forms lose
authority immediately and expire through normal cleanup. Drain old versions
and restart in-progress browser visits when rolling out this change.

The session ends after `maxSessionTime` (24 hours by default). A successful
credential write resets `storageTtl` (the session cap by default), subject to
the original deadline, known provider expiry and access expiry when refresh
is impossible. Reads, approvals and refresh leases do not reset it. Credentials
require validated access expiry. Expired state immediately loses authority.
Each replica removes up to 100 expired rows per table per pass, every minute
or after one second while [backlog remains](telemetry.md). The protected lease carries a random
fence and a durable marker set just before writing the refresh form. Takeover
of an unmarked lease can proceed. A marked lease with no committed outcome
requires reconnection. Neither a late response nor a late authorization
failure can change a newer version. A refused access token is retired only
if the credential version still matches.

Each [on-demand refresh](interactive.md#refresh-and-recovery) claims a
30-second lease capped by caller authority and the grant's current storage
deadline. After connection setup, the form writer verifies ownership and
authority on the primary and commits the marker. It checks cancellation
and expiry again before handing over the form. No transaction or lock
spans network I/O with the provider. Contenders wait within their own request budgets
and reread from the primary. An owner that loses its lease also checks for
a winning refresh of the same approved generation. It cannot adopt a new
connection or resubmit its own exchange. Only a successful fenced credential write
advances the version and storage interval. A live owner can release its
lease after a clear transient rejection or if it can prove the transport
never started writing the refresh form. After cancellation the owner allows
up to one second for a conditional release. This adds no time to provider
or tool requests. An unmarked lease can expire naturally if cleanup fails.
If the owner crashes, replicas
must rely on the durable dispatch marker. After a lost database
acknowledgement, the next request reads authoritative state and never
repeats an uncertain rotation.

Preserve the key ring and wrapping certificates through
[rotation](interactive.md#shared-state-and-rollout). Drain before changing
destination, identity, lifetime or trust settings. Purge affected grants and
pending logins before any rollback that might restore old access. Keep
credentials, database parameters and payloads out of traces, logs and
support bundles.

## Recovery

If a restore or failover could have lost acknowledged changes, keep traffic
closed. Stop all writers and fence the former primary. Restore in isolation.
Verify that the target is the designated writable primary. A successful
health probe alone cannot establish that the restored state is current.

For database-wide uncertainty, treat all sessions and grants as affected.
The [offline recovery script](../scripts/invalidate-restored-state.sql)
**permanently deletes** all grants, approvals, leases, pending transactions,
portal tokens, codes, authorizations and Data Protection keys in this database.
It expects both schemas with the default OAuth table locations. Retain a
protected offline backup for incident investigation. With an administrative
connection to the isolated target, run

```sh
psql -X -v ON_ERROR_STOP=1 -f scripts/invalidate-restored-state.sql
```

Require a successful exit and `invalidated = t` on the authoritative primary.
If verification fails, keep traffic closed. Check the client registrations,
policy, mounts and signing credentials against current configuration. Restart
every replica so none can use cached keys. Check readiness and confirm a
previous reference, authorization code and login state fail. Reopen only
after those checks pass. Require fresh authorization and consent. Never
restore older keys or data over a serving installation.

## Verification

With the [source test environment](../README.md#verify-from-source) configured
and a Release build, run the storage tests on Linux with Docker. The tests
create disposable PostgreSQL databases, use synthetic keys and exercise
the recovery script only against an isolated restore.

```sh
dotnet test --solution MCPKoskino.slnx --configuration Release --no-build --filter-method '*Grant*'
```

[GrantTests](../tests/MCPKoskino.Portal.Host.Tests/GrantTests.cs) covers
isolation, expiry, concurrent changes and retention.
[OAuthTests.Grants](../tests/MCPKoskino.Portal.Host.Tests/OAuthTests.Grants.cs)
covers migration, readiness, key rotation and stale backups across replicas.
Run the same test command with `--filter-method '*Refresh*'` for
[controlled rotation and recovery](../tests/MCPKoskino.Portal.Host.Tests/OAuthTests.Refresh.cs)
across two replicas, including dropped replies, takeover, revocation and
continuation expiry.
For [local HTTPS on Colima](local-https.md), run the synthetic profiles
individually from the repository root with loopback port 18443 available.

```sh
tests/compose-smoke.sh
python3 tests/https/smoke.py
python3 tests/https/deployment_smoke.py
```

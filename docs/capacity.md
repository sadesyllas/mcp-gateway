# Replica limits and failure handling

Send each request to any ready replica behind a [trusted TLS ingress](configuration.md).
Share the authoritative PostgreSQL primary, protected key ring, signing and
encryption files, registration data and one configuration revision. Probes
do not establish that the revision or database history is current. For a
policy or trust change, close admission at ingress, drain all old replicas,
[retire affected state](grant-storage.md#recovery), then validate and start
the replacement set. Check both replicas before reopening. Never mix old and
new security policies during a rolling update.

## Replica-local admission

These are fixed safety limits, independent on each process. They provide no
fleet-wide quota. Allow for uneven balancing, the sum of pool sizes across
replicas and a restart resetting local rate counters. Use an ingress limit
for a fleet-wide quota. Size PostgreSQL and the backend services separately.

| Resource | Limit per replica |
| --- | --- |
| Valid routed request | 1 MiB request body. Each portal admits up to 2,400 starts per one-second fixed window, including attempts later refused. |
| Entra and backend return and handoff routing | Eight concurrent lookups before portal selection. No handle is consumed until the originating portal also admits the request. |
| Concurrent requests | 64 per configured portal, 128 total |
| Interactive routes and reference validation | 32 per portal and 64 total before authentication, reserving room for direct traffic |
| Interactive OAuth routes | Within the preceding limit, 16 per portal and 32 total across authorization, connection, callback, token and revocation routes |
| Interactive routes on portals with managed backends | Within the preceding limit, eight per portal and 16 total for all such portals. Includes authorization, token redemption and revocation. |
| Browser routes on portals with managed backends | Within those eight, four per portal and eight total for backend decisions, backend callbacks, handoffs and receipts combined. A separate four per portal and eight total cover Finish and Cancel, connection management, sign-out, Entra callbacks and their handoffs. |
| Direct MCP authentication | 32 per portal and 64 total until authorization completes. Tool processing releases this reservation. |
| Authorized MCP principal | 200 starts per one-second fixed window and 8 concurrent per portal, shared across clients of the same identity |
| Optional direct browser handoff | 16 concurrent writes. Skip immediately when full. |
| Backend work | 16 concurrent per backend ID across portals. Direct grant or form work has an additional shared ceiling of 32. |
| Initial grant checks | 16 concurrent per backend ID across portals, shared by direct and reference callers. At most four of these may check eligibility without a backend slot. |
| List | Four discoveries at a time for at most 30 seconds. Per-backend response byte, tool and page budgets still apply. |

The authentication scheme selector also determines which reservation a
bearer needs. A stalled Entra configuration fetch or interactive client
metadata lookup cannot occupy every reference validation slot. Even
early refusals on OAuth routes suppress caching and referrers.

The browser limits apply before the portal consumes one-use state and last
through the response. A page may inspect multiple grants or move to the
next backend after a decision. For that reason each browser group shares
its limit across backend IDs. A user can receive 429 even if their own
backend is healthy. Refusal leaves the form or callback available until
its original expiry, subject to normal checks.

A single stalled backend ID can occupy up to 16 MCP operations plus
four eligibility probes across all mappings, names and bearer types.
Even if every one of those 20 requests uses a reference on the same
managed portal, all interactive work together can add at most eight.
**At least four of 32 store slots remain available** for unrelated
reference work, including discovery, fixed calls and other managed
backends. Across the replica, the same backend plus interactive work
on managed portals can use 36 of 64. Including interactive traffic on
other portals brings the maximum to 52, leaving 12. These bounds cover
one stalled backend ID. Multiple IDs, other simultaneous MCP traffic,
caller or rate limits, or insufficient PostgreSQL capacity can still
limit service. Admission slots do not reserve database connections.

The host applies browser limits before store admission. On a shared
callback host it first uses one of eight routing slots to read the
protected return, then checks the originating portal before consuming
it. A refused sign-in, redemption or revocation also receives 429 and
`Retry-After: 1`. The client can submit a fresh request after the delay
if the code or form is still valid. Treat a refused revocation as
incomplete. Never automatically repeat a dispatched request.

[Browser transactions](grant-storage.md#concurrent-browser-actions)
acquire a shared sign-out guard only after staging grant changes or code
issuance. A stalled grant does not hold that guard while waiting on its
row. Keep on a different connection and Finish can proceed independently,
including for the same portal and user. A wait on the final cutoff or
backend state write still counts against all applicable deadlines.
Expired backend handoffs roll back without a redirect.
A failed callback releases its transaction before attempting to retire
its own receipt with a separate one-second budget. This ordering is
separate from the request limits above.

If caller access expires while PostgreSQL writes the authenticated
[shared Entra handoff](interactive.md#expired-entra-handoff), the protected
row may commit with its original deadline already past. An HTTP 302 to
`/entra/resume` then leads to HTTP 400 before the wizard opens. This grants
no access, starts no session or backend login and leaves existing sessions,
grants and permissions unchanged. Start a fresh sign-in.

Admission never waits in a queue. HTTP 429 carries `Retry-After: 1`.
Partial lists omit a saturated backend while retaining healthy members.
A busy backend still skips callers without required relay headers and
workloads on an interactive backend. A grant check also skips clients
without approval. These checks use a store reservation and perform no
provider exchange or refresh. If a store or check slot is unavailable,
the portal cannot establish eligibility. Even a client without approval
may then receive 429.
If all eligible discoveries are unavailable and at least one is saturated,
the list returns 429. A refusal leaves a one-use form handle unconsumed.
Immediate continuation rounds keep their reservation.
Caller-assisted resumes enter admission again and keep the original logical
[continuation budgets](configuration.md). A lost response or timeout can
mean a call ran. Never automatically replay it.

An admitted HTTP exchange has a 60-second safety ceiling from before
authentication through response writes, even for a longer configured
backend timeout. At the ceiling the server aborts the exchange. Shorter
limits still win. Operational PostgreSQL uses at most three seconds for
connection or pool acquisition and five seconds for command timeout.
Stricter mounted values still apply. Migration contexts use the mounted
settings. Allow time for cancellation and rollback. Monitor
[rate limits and dependency outcomes](telemetry.md) alongside pool use.

## Probes and drain

Restrict probes to internal traffic. Liveness stays independent of provider
and database health. Readiness checks configuration and the required
writable tables with a two-second cancellation budget. No admission slot
is needed for either probe. A collector or individual provider outage
does not make the host unready. A schema outage or an exhausted pool
can remove all replicas from normal ingress, even if a direct JWT and a
fixed backend can still work on an individual replica.

Budget one dedicated publication session in addition to the runtime pool
per interactive replica. A short query on that session checks the accepted
generation before each runtime connection opens. After an interruption,
[lock recovery](grant-storage.md#recovery) must succeed before the replica
resumes database work. Check readiness and both authentication paths on each
replica. For possible data loss, follow [offline recovery](grant-storage.md#recovery)
before reconnecting any writers. During shutdown remove the replica from
ingress, allow routes to converge, then signal termination. The host
rejects new work while stopping and gives Kestrel up to 65 seconds to
drain. Add ingress propagation time and termination margin to the platform
grace period. Never route a failed in-flight tool request to another host.

## Repeat the controlled measurements

Use a Linux checkout and the [source test environment](../README.md#verify-from-source)
with Docker, cgroup v2 and the Release build. Run the capacity cases alone.
They start disposable PostgreSQL and use only synthetic credentials, local
processes and loopback HTTP. They do not use the private local profile.
The `GrantRecoveryPurges` test also checks offline restore, fencing the former
database, two callers, and two reopened hosts.

```bash
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*ReplicaCapacity*'
cat tests/MCPGateway.Portal.Host.Tests/bin/Release/net11.0/TestResults/{capacity,cleanup,recovery}.tsv
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*GrantRecoveryPurges*'
dotnet test --solution MCPGateway.slnx --configuration Release --no-build --filter-method '*Admission*'
```

[Workload](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.Capacity.cs),
[faults](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.CapacityFaults.cs),
[cleanup checks](../tests/MCPGateway.Portal.Host.Tests/CapacitySweeps.cs)
and [measurement code](../tests/MCPGateway.Portal.Host.Tests/CapacityMeasurements.cs)
run as assertions in the normal test suite too. Use only a successful,
isolated run for timing. Other tests share the process. Retain all three
reports before repeating the run. Inspect failures and remaining rows even
on a passing run. Recovery does not erase failed attempts. Do not copy raw
service or database logs into reports.

### Sample environment and interpretation

The [full sample](capacity-sample.tsv) used SDK 11.0.101 Release on Linux
arm64, a Colima VM on an Apple M5 Pro with four virtual CPUs and
7.74 GiB RAM, Docker 29.10.2,
and one PostgreSQL 18 Alpine container (image ID prefix `8b91ad9fee48`).
The load generator, Kestrel HTTPS round-robin balancer, two independent
Kestrel hosts and controlled wire peer shared one test process. The
balancer alternated 1,548 MCP POSTs, with no affinity. Each replica used a
distinct Npgsql pool of eight connections to the same database, plus one
dedicated, unpooled publication session. The test sets different application
names for the two pools and keeps a separate observer. Ordinary in-process
integration tests can share a pool. Process scheduling, JIT, pooled sockets,
test assertions and recording requests all affect these short runs.

The two backend IDs used independent fixed and managed OAuth credentials.
A workload list reached one wire target. An approved reference list
reached both concurrently. Each returned one page with three tool
definitions, of which one passed policy and schema checks. Calls performed
fresh discovery and listing before sending two short string arguments.
The reply had one text part and a structured count. The fixture returned
1,379,838 JSON response bytes in total, including the direct baseline.
Actual provider network time, production TLS between hosts, WAN clients,
large catalogs and long-running tools are outside this sample.

### Observations

Rates are completed foreground operations per second. Percentiles use nearest
rank over wall time in milliseconds. Each 100-operation row used eight
closed-loop clients except form resumption, which used six. A form operation
includes both HTTP requests. In this sample all normal foreground work
succeeded and no timeouts were recorded. There is no numeric pass threshold.

| Work | Operations/s | p50 | p95 | p99 |
| --- | ---: | ---: | ---: | ---: |
| Direct backend list | 15,728 | 0.14 | 2.78 | 4.12 |
| Warm workload list | 2,600 | 2.41 | 6.60 | 7.07 |
| Direct backend call | 93,249 | 0.04 | 0.08 | 0.13 |
| Workload JWT, fixed | 3,892 | 1.73 | 4.03 | 5.17 |
| Delegated JWT, fixed | 3,405 | 1.86 | 4.55 | 5.02 |
| Reference, fixed | 803 | 8.55 | 17.70 | 23.41 |
| Delegated JWT, grant | 244 | 32.14 | 34.37 | 38.58 |
| Reference, grant | 203 | 38.53 | 44.49 | 45.65 |
| Reference list | 273 | 28.64 | 32.19 | 33.91 |
| JWT grant, one state-only continuation | 120 | 66.65 | 71.29 | 73.03 |
| Reference grant, one form resume | 72 | 76.81 | 121.26 | 130.43 |

The first workload list on each fresh portal took about 13 ms. These two
observations represent cold discovery after setup, with already running
hosts and a shared runtime. Warm lists still reached the backend every
time. Versus a single direct HTTP exchange, the median added time was
2.27 ms for a warm workload list and 1.69 ms for a workload call. This
includes the HTTPS hop, authorization, catalog checks and extra exchanges.
The direct cases are very short loopback samples. The median difference
between reference and delegated JWT fixed calls was 6.68 ms.

### Database and resource costs

The TSV records total process CPU milliseconds and end-of-phase resident
MiB. RSS ranged from 338 to 383 MiB. The PostgreSQL container used
3.01 CPU seconds and its cgroup memory rose from 137 to 165 MiB across
the matrix. These totals include test observation costs.

The OAuth, grants and publication columns report completed EF commands
and p50/p95/p99 in ms, including network time to the driver. They exclude
transaction control and reading the rest of a result stream. OAuth includes
the interaction and OpenIddict table sweeps. Publication counts standalone
deployment checks. Advisory statements that also check deployment belong
to grants and appear again in the advisory subset. The grants column also
includes sweep clock reads. Open durations include publication guard time
and new physical connections when required. They give an upper bound on
pool queue time. Zero means no observations. Active connections and
sessions waiting on locks are sampled maxima from PostgreSQL, excluding
the observer. Polling every 10 ms plus query time can miss short waits.

- Fixed JWT calls used no EF commands. A fixed reference call averaged
  two OAuth commands including the dispatch check, plus two publication
  checks. Managed calls added 20 grant commands and four publication
  checks for four reads of the same grant.
- With a single shared grant and 1, 4, 8 and 12 concurrent reference
  clients, throughput was 109, 217, 207 and 204 calls/s. At 12 clients
  11 sessions were observed waiting on locks. Advisory p95 rose from
  0.37 to 16.06 ms and end-to-end p95 from 11.67 to 70.90 ms. Connection
  open p95 was at most 1.67 ms in those steps. This suggests saturation
  at the single grant's transaction lock. More replicas alone would still
  contend on that grant.
- A controlled clock advanced 61 seconds after issuance of a 60-second
  bearer. Twelve concurrent delegated calls triggered one 100 ms simulated
  rotation and 11 lease contention events. The calls finished at p50
  253 ms and p95 259 ms. No second refresh used the same token.

### Cleanup during load and recovery

The fixture stops both scheduled loops and waits for them to exit. It
then drives the same workers without idle delays. Each replica awaits its
own previous pass. Replicas run independently without waiting for a
matching round on the other host. The test rejects overlapping passes on
one replica and requires overlap between workers in every two-worker phase.
In mixed phases it also checks that a store operation finishes while a
foreground request is in flight.

Each pass visits grants and then OAuth. A normal return can mean either
no backlog or a failed store visit. The [cleanup report](cleanup-sample.tsv)
counts each store’s attempts, successes, failures and interruptions from
its operation counter. A pass earns credit only when both visits succeed.
Pass rates use elapsed time from the first start through the last worker’s
completion. The pass percentiles include all attempts. The capacity report
counts only foreground operations over the whole phase, so standalone
cleanup has zero requests. Database and process costs include the active
workers. This report covers manually driven passes. Startup and shutdown
of the scheduled loops can log additional operations outside these phases.

Each seeded table starts with 450 rows. The grant backlog consists of
expired continuations. The OAuth backlog consists of expired interactions
and revoked tokens just past 14 days of retention. For every row below,
both stores reported six successes in six attempts. No rows remained.

| Backlog and foreground work | Passes on A / B | Complete passes/s | Pass p50 / p95 / p99 ms | Drain by ms |
| --- | --- | ---: | --- | ---: |
| Grants only | 3 / 3 | 173.07 | 11.430 / 12.863 / 12.863 | 1,049 |
| OAuth only | 3 / 3 | 165.08 | 11.036 / 14.071 / 14.071 | 1,045 |
| Both | 3 / 3 | 165.83 | 11.246 / 13.619 / 13.619 | 1,048 |
| Both during recovery, eight clients | 0 / 6 | 54.02 | 16.101 / 27.305 / 27.305 | 1,364 |
| Both during rotation, ten clients | 3 / 3 | 111.85 | 13.331 / 27.468 / 27.468 | 1,484 |

Drain times are wall-clock upper bounds through the final row counts.
They include one second of seeded lag, setup and all foreground work.
The controlled clock advances independently for rotation.
[Scheduled cleanup](grant-storage.md#idle-cleanup) can wait up to a
minute for the next regular pass. If any rows remain after six passes,
the fixture records the counts and allows up to five separately reported
single-worker passes of up to 100 deletions per table. It checks each
additional pass and requires a complete drain.

Three deliberate faults are separate from those measurements. Hiding
the continuations table failed one grant visit. Hiding the token table
failed one OAuth visit. In each case the other store succeeded, yielding
zero complete passes out of two. Both stores succeeded on the next pass
after restoration. For the interruption, worker A committed 100 continuation
deletions before blocking on the interaction table. Cancellation interrupted
OAuth, leaving 350 continuations, 450 interactions and 450 tokens, verified
25 ms after setup began. Worker B took over during foreground traffic.

Each mixed phase sent 114 calls and lists through the balancer across
two workload principals, one delegated user and that user’s reference
client. The rotation phase advanced the clock again, triggering one
refresh and nine contention events.

| Foreground clients and workers | Requests/s | Request p50 / p95 / p99 ms | OAuth / grant / publication commands | Open p95 ms | Peak lock waits |
| --- | ---: | --- | --- | ---: | ---: |
| Baseline, 8 clients | 312 | 32.25 / 51.46 / 59.56 | 69 / 1,265 / 322 | 1.00 | 7 |
| Recovery, 8 clients and 1 worker | 343 | 29.81 / 44.43 / 49.38 | 117 / 1,325 / 478 | 0.78 | 7 |
| Rotation, 10 clients and 2 workers | 242 | 28.66 / 249.59 / 265.35 | 117 / 1,565 / 530 | 0.81 | 9 |

The tables show the first of five isolated runs. Across those runs each
store completed 150 of 150 measured visits with no catch-up passes. Every
run also detected both injected failures and the interruption. The final
two runs additionally asserted that the worker propagated cancellation.
The spread limits what these short samples predict for another deployment.

| Mixed rotation | Requests/s | Complete passes/s | Drain by ms |
| --- | ---: | ---: | ---: |
| Run 1 | 241.61 | 111.85 | 1,484 |
| Run 2 | 112.76 | 43.53 | 2,021 |
| Run 3 | 129.68 | 45.87 | 1,895 |
| Run 4 | 192.44 | 86.44 | 1,597 |
| Run 5 | 214.58 | 92.26 | 1,540 |

An earlier exploratory 12-client baseline encountered HTTP 429. Round
robin balances starts but can leave more than eight outstanding requests
from a principal on one host. The comparison uses eight foreground clients
with and without recovery to avoid that admission effect. The faster
second phase does not imply a speedup from cleanup. These short sequential
samples include scheduling and warm-up effects.

### Failure and recovery sample

The [recovery sample](recovery-sample.tsv) uses a separate pair and a stalled OTLP receiver.
Times below are elapsed milliseconds. Readiness and live checks run on
both peers. Recovery time starts when the fault is removed. No application
request is retried. After each storage fault both initial readiness probes
and both first managed reference calls succeeded. A different run can
encounter stale pooled sockets and additional failed probes.

| Fault | During failure | Recovery |
| --- | --- | --- |
| Collector stall | Both probes and eight reference calls completed in 339 ms | Drop counter observed 3,137 ms after release |
| Spike at the caller limit | 16 stalled fixed calls, 32 of 32 additional calls returned 429. Independent managed call and probes completed within 100 ms | Outstanding calls and one fresh call completed in 7 ms |
| Managed backend hang | One dispatch, cancellation and sanitized error in 5,004 ms | Fresh call completed in 22 ms |
| Locked grant | Independent reference fixed call and probes completed by 28 ms. Managed call failed by 5,018 ms without dispatch | Ready in 6 ms, both calls complete in 46 ms |
| OAuth token table removed | Two references returned 503 within 3 ms. Direct grant call worked | Ready in 7 ms, both calls complete in 48 ms |
| Grants table removed | Both managed calls returned protocol errors within 8 ms without dispatch. Fixed reference call worked | Ready in 4 ms, both calls complete in 28 ms |
| Both pools fully borrowed | Direct fixed call completed by 4 ms. Both readiness probes failed by 2,009 ms. Both references timed out waiting for a connection and returned 503 by 3,006 ms | Ready in 16 ms, both calls complete in 65 ms |
| Primary terminated connections and refused new ones | Two reference 503s by 12 ms. Direct managed access failed closed and direct fixed access succeeded | Ready in 34 ms, both calls complete in 56 ms |

Each fault and subsequent recovery has its own timer. Pool exhaustion
measurements share one start time for the two reference requests, the
independent fixed call and then the probes. The fixed call still completed
with all connections held. Its elapsed time includes scheduling and
transport. This test does not isolate the cause of the delay.

The [admission tests](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.AdmissionDependencies.cs)
also hold 16 interactive sign-ins and 32 direct validations open on
one host without managed backends. Reference lists and readiness continue
while excess sign-ins and validation requests receive 429. These tests check refusal and
recovery separately from the workload measurements.

The [grant admission tests](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.AdmissionGrants.cs)
lock grant rows in PostgreSQL while four principals send 32 managed
requests. At most 16 checks wait on locks. With 16 calls already stalled
at the provider, only four checks wait. Excess calls receive 429. Another
reference client can still discover the server, call the fixed backend
and list its tools. The tests cancel one blocked request, unlock the
rows and confirm that a refused form can resume exactly once.

The [mixed admission tests](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.AdmissionMixed.cs)
submit 16 browser actions and 16 managed calls to one replica. They hold
grant locks during Keep actions and calls from two principals, then test
a stalled issuer metadata endpoint during Connect actions and 16 distinct
refreshes. Each case runs with either group arriving first. Four browser
actions and all 16 calls reach the stall. The 12 other browser submissions
receive 429 with retry guidance. Readiness, reference discovery, direct
and reference fixed calls and an independent managed call all succeed.
After release each managed call runs once, each expired grant refreshes
once and a refused browser form succeeds once.

The [Finish tests](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.AdmissionFinish.cs)
lock four grant rows while four Keep actions and 16 managed calls wait
on one replica. They submit 12 Finish forms, three per owner, for the
same owners and then different owners. With only grants locked, Finish
can complete during the stall. With code insertion blocked as well,
four submissions reach issuance and eight promptly receive 429.
Independent discovery, direct and reference fixed calls, a different
managed call, partial lists and readiness still work. Refused forms
can complete once on the other replica. The gate tests also check the
28-slot and 52-slot arithmetic with held admissions across portals.

The [shared callback tests](../tests/MCPGateway.Portal.Host.Tests/OAuthTests.AdmissionHandoff.cs)
bound unresolved callback lookups at eight and block a connection shared
by two portals. During the wait, one host
refuses sign-out, provider callbacks, browser handoffs and a receipt.
The second host accepts those handles once. One direct call reaches
the backend after release, and sign-out revokes the selected session.
These contention tests use the driver's default pool in a shared test
process and two dedicated publication sessions. They do not establish
a minimum pool size.

The two schema outages, pool exhaustion and primary outage made the
affected replicas unready while liveness continued. The isolation checks deliberately addressed those hosts in the
test network. A production balancer should withdraw them. After revocation,
disconnect and consumption of a pending login, the test stopped both
writers, changed the fixed tool policy and verified both replacements
sequentially in 195 ms. Neither the old access nor the newly denied tool
reached the backend. The separate stale backup test exercises a restore
into an isolated database, including a grant expired after backup.

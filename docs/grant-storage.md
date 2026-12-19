# Backend grant storage

An interactive portal with at least one `interactiveOAuth` backend requires
Redis 8 and the [shared PostgreSQL key ring](interactive.md#shared-state-and-rollout).
Empty and direct-only portals need no additional secrets. The storage adapter
does not by itself enable the backend sign-in flow.

## Provision a primary

Use a dedicated Redis 8 primary on a private network with TLS, a certificate
valid for its DNS name and a CA trusted by the portal container. Keep clocks
synchronized. Disable access through the default user and restrict the portal
ACL to its own prefix. For example, assign a dedicated user the following
permissions in addition to its separately provisioned password.

```text
~grants:v1:* +ping +echo +hello +info +client|setinfo +client|setname +eval +evalsha +time +hget +hmget +hset +hsetex +hdel +del +pexpireat +pexpiretime
```

Mount a read-only file named `redis_connection` in the portal's
`SecretDirectory`. The JSON below uses synthetic values. TLS and server
identity verification are mandatory.

```json
{"host":"grants.example.org","port":6380,"user":"portal","password":"replace-with-a-private-value"}
```

For local Compose, supply a TLS-enabled Redis endpoint reachable by the
portal container. Add a portal-only secret mount to the private override at
the selected secret directory. The default development Redis is a disposable
plaintext dependency and cannot store interactive credentials through this
adapter. The integration suite provisions a separate TLS Redis with synthetic
certificates and an isolated client trust configuration. On OpenShift, add the
file to the portal's ExternalSecret mapping and mount it with the other
[portal secrets](configuration.md#openshift-file-mounts). Restart all replicas
after changing credentials. Run `--validate` to check the file. Readiness
checks connectivity to the primary when grant storage is configured.

## Lifecycle and recovery

Each portal, delegated principal and backend ID owns one opaque Redis hash.
The protected grant, client permissions and single-use transactions are
distinct fields. Replacing a grant removes previous approvals. A transaction
lasts at most ten minutes, bounded by the initiating caller's expiry and any
shorter remaining key lifetime. A disconnected, expired or evicted grant
requires a new login. A Redis or key-ring error makes the operation unavailable.

The session ends after `maxSessionTime` (24 hours by default). A successful
credential write resets `storageTtl` (the session cap by default), subject to
the original deadline, known provider expiry and access expiry when refresh
is impossible. Reads and approvals do not reset it. Credentials require a
validated access expiry. Preserve the PostgreSQL key ring and its wrapping
certificates through [rotation](interactive.md#shared-state-and-rollout)
until all dependent grants, transactions and sessions have ended.

Drain all replicas before changing destination, identity, lifetime or trust
settings. Changed bindings prevent reading previous grants. If reverting to an
earlier configuration could restore old access, purge affected state before
the change. Keep grants and consent out of application logs, Redis command
traces and support bundles.

After a failover or restore that may have lost acknowledged changes, block
traffic and stop all writers. Fence the former primary and provision an empty
dedicated Redis instance or remove every key under `grants:v1:*` with a
separate administrative identity. Verify the namespace is empty on the
authoritative primary before restarting any replicas. Follow the separate
PostgreSQL recovery procedure if portal state was also affected. Require new
connections and consent. Never serve from a stale replica or restore a grant
backup over active state.

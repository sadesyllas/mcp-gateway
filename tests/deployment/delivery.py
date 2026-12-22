"""Exercise the Docker-only profile and release image on isolated synthetic volumes."""

import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import time

from render import validate

PROJECT = "mcpgateway-delivery-" + secrets.token_hex(8)
COMPOSE = ["docker", "compose", "-p", PROJECT, "-f", "compose.yaml", "-f", "compose.disposable.yaml"]
PSQL = ["exec", "-T", "postgres", "psql", "-XqAt", "-U", "postgres", "-d", "gateway", "-v", "ON_ERROR_STOP=1"]
HOST = "cloudflare-mcp.mcpgateway.test"
AUTH = "auth.mcpgateway.test"


def run(*args, data="", fail=False):
    result = subprocess.run(args, text=True, input=data, capture_output=True, timeout=300)
    # Never echo SQL, credentials, handoffs or complete subprocess output.
    assert "seeded-" not in result.stderr
    if (result.returncode != 0) != fail:
        raise AssertionError((args[:4], result.returncode, "expected failure" if fail else "expected success"))
    return result.stdout.strip()


def compose(*args, **kwargs):
    return run(*COMPOSE, *args, **kwargs)


def sql(statement):
    return compose(*PSQL, data=statement)


def fixture(code):
    compose("run", "--rm", "--no-deps", "-T", "--entrypoint", "python3", "fixtures", "-",
            data="from pathlib import Path\nimport json\n" + code)


def portal(*args, **kwargs):
    return compose("run", "--rm", "--no-deps", "-T", "portal", *args, **kwargs)


def fingerprint(directory=None):
    args = ["--ConfigDirectory", directory] if directory else []
    return re.search(r"^Graph ([A-F0-9]{64})$", portal("--validate", *args), re.M)[1]


def publish(graph):
    preview = dict(line.split() for line in portal("--cleanup-preview", graph).splitlines())
    receipt = preview.pop("Receipt")
    assert preview == dict(line.split() for line in portal("--cleanup-apply", graph, receipt).splitlines())
    portal("--cleanup-apply", graph, receipt, fail=True)
    assert sql("SELECT accepted IS NOT NULL AND pending IS NULL FROM backend_auth.deployment") == "t"
    return preview


def start(count=1):
    compose("up", "--wait", "--wait-timeout", "60", "--no-deps", "--scale", "portal=" + str(count), "portal")


def role_change():
    gate = Path("scripts/check-cutover.sql").read_text()

    def check(fail):
        compose(*PSQL, "-v", "retired=gateway_a", "-v", "successor=gateway_b", data=gate, fail=fail)

    password = secrets.token_hex(32)
    sql("CREATE ROLE gateway_b LOGIN PASSWORD '" + password + "';")
    check(True)
    sql("ALTER ROLE gateway_a NOLOGIN")
    check(True)  # Existing sessions can still write after NOLOGIN.
    compose("stop", "portal")
    sql("REASSIGN OWNED BY gateway_a TO gateway_b;")
    check(False)
    compose("exec", "-T", "postgres", "psql", "-X", "-U", "gateway_a", "-d", "gateway",
            data="SELECT 1", fail=True)
    # The disposable mounted connection must change too.
    portal("--cleanup-preview", fingerprint(), fail=True)
    fixture("Path('/files/oauth_database').write_text('Host=postgres;Database=gateway;Username=gateway_b;Password="
            + password + "')")
    sql(Path("tests/deployment/legacy.sql").read_text())
    check(False)
    start()
    assert sql("""
        SELECT to_regclass('backend_auth.grants') IS NULL
          AND to_regclass('backend_auth.mappings') IS NULL
          AND NOT EXISTS (SELECT FROM backend_auth.named_grants)
          AND NOT EXISTS (SELECT FROM backend_auth.logins)
          AND EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Id"='unrelated' AND "Status"='valid')
          AND EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261220123621_Retention')
          AND EXISTS (SELECT FROM backend_auth."__EFMigrationsHistory" WHERE "MigrationId"='20261220123622_Retention')
        """) == "t"
    compose("stop", "portal")
    sql("CREATE TABLE backend_auth.grants (obsolete int)")
    portal("--cleanup-preview", fingerprint(), fail=True)
    compose("up", "--wait", "--no-deps", "--wait-timeout", "15", "portal", fail=True)
    assert "Backend store setup failed" in compose("logs", "portal")
    compose("stop", "portal")
    sql("DROP TABLE backend_auth.grants")
    print("Login turnover, legacy retirement, mixed-schema refusal and both migration histories passed.", flush=True)


def forwarding():
    # Only loopback emulates the ingress. No other Docker peer can forward.
    def status(host, proto, path, expected, origin=None):
        headers = ["--header=Host: service", "--header=X-Forwarded-Host: " + host,
                   "--header=X-Forwarded-Proto: " + proto]
        if origin:
            headers.append("--header=Origin: " + origin)
        result = compose("exec", "-T", "portal", "sh", "-c", 'wget -SO/dev/null "$@" 2>&1 || true',
                         "probe", *headers, "http://127.0.0.1:8080" + path)
        assert f"HTTP/1.1 {expected} " in result

    metadata = "/.well-known/oauth-authorization-server"
    status(HOST, "https", metadata, 404)
    compose("stop", "portal")
    fixture("""p = Path('/graph/defaults.json')
settings = json.loads(p.read_text())
settings['trustedProxies'] = ['127.0.0.1']
p.write_text(json.dumps(settings))
# Reproduce kubelet's projected directories and per-file symlinks.
for root in (Path('/graph'), Path('/files')):
    entries = list(root.iterdir())
    revision = root / '..revision'
    revision.mkdir()
    (root / '..data').symlink_to(revision.name)
    for entry in entries:
        entry.rename(revision / entry.name)
        entry.symlink_to(Path('..data') / entry.name)""")
    # Proxy changes are trust changes and require explicit offline publication.
    publish(fingerprint())
    start(2)
    status(HOST, "https", metadata, 200)
    status(HOST, "http", metadata, 400)
    status(HOST, "https", metadata, 403, "https://invalid.example.org")
    status(AUTH, "https", metadata, 404)
    status(AUTH, "https", "/signin-entra", 400)
    status(AUTH, "https", "/signin-backend", 400)
    status(HOST, "https", "/signin-backend", 404)
    print("Exact forwarding peer, scheme, origin and callback separation passed.", flush=True)


def mapping_roundtrip(files):
    # Stage the intended OpenShift graph outside the active definition directories.
    # A missing mapping can still be valid JSON, so compare both fingerprints before apply.
    root = "/etc/mcpgateway/graph"
    original = json.loads(files["portals/cloudflare-mcp.json"])
    initial = fingerprint()
    generation = sql("SELECT generation FROM backend_auth.deployment")
    mappings = sql("SELECT count(*) FROM backend_auth.named_mappings")
    label = {"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa": {"displayName": "Engineering desktop"}}
    for portal_file, publish_change in [
        ({**original, "directApplications": label}, False),
        ({**original, "backends": []}, True),
        (original, True)
    ]:
        intended = {**files, "portals/cloudflare-mcp.json": json.dumps(portal_file)}
        fixture(f"""for name, text in {intended!r}.items():
    path = Path('/graph/intended', name)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text)""")
        expected = fingerprint(root + "/intended")
        if publish_change:
            portal("--cleanup-preview", expected, fail=True)
        fixture(f"Path('/graph/portals/cloudflare-mcp.json').write_text({json.dumps(portal_file)!r})")
        assert fingerprint() == expected
        if publish_change:
            counts = publish(expected)
            # The previous HTTPS probe left one uncompleted /authorize handoff.
            assert counts["obsoleteInteractions"] == "1"
            assert all(value == "0" for key, value in counts.items() if key != "obsoleteInteractions"), counts
            again = publish(expected)
            assert all(value == "0" for value in again.values()), again
        start()
        assert (sql("SELECT generation FROM backend_auth.deployment") == generation) == (not publish_change)
        assert (sql("SELECT count(*) FROM backend_auth.named_mappings") == mappings) == bool(portal_file["backends"])
        compose("run", "--rm", "-T", "--no-deps", "probe")
        start(2)
        compose("stop", "portal")
        generation = sql("SELECT generation FROM backend_auth.deployment")
    assert fingerprint() == initial
    print("Label restart, mapping removal, reapplication and rollback on retained volumes passed.", flush=True)


def retire():
    # Add a second interactive portal, then remove it while the first stays assigned.
    fixture("""p = Path('/graph/portals/cloudflare-mcp.json')
other = json.loads(p.read_text())
other.update(id='west', hosts=['west.example.org'], origin='https://west.example.org')
p.with_name('west.json').write_text(json.dumps(other))""")
    changed = fingerprint()
    publish(changed)
    start()
    compose("stop", "portal")
    # Tag an active token for each client binding. The two opaque revisions
    # permit observing selective retirement without hardcoding their hashes.
    sql("""
        INSERT INTO "OpenIddictTokens" ("Id","Subject","Status","CreationDate","ExpirationDate")
        SELECT "Id", replace("Revision"::text,'-','') || '.' || repeat('b',32),'valid',now(),now()+interval '1 hour'
        FROM backend_auth.named_mappings WHERE "Id" LIKE 'client:%'
        """)
    fixture("Path('/graph/portals/west.json').unlink()")
    portal("--cleanup-preview", changed, fail=True)
    assert publish(fingerprint())["retiredTokens"] == "1"
    assert sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Id" LIKE 'client:%' AND "Status"='valid'""") == "1"
    fixture("""p = Path('/graph/portals/cloudflare-mcp.json')
direct = json.loads(p.read_text())
del direct['oauth']
direct['backends'] = []
p.write_text(json.dumps(direct))""")
    graph = fingerprint()
    assert publish(graph)["retiredTokens"] == "1"
    assert publish(graph)["retiredTokens"] == "0"
    assert sql("""SELECT count(*) FROM "OpenIddictTokens" WHERE "Id" LIKE 'client:%' AND "Status"='valid'""") == "0"
    print("Preview counts, removal, stale graph and receipt rejection, detach and repeat sweep passed.", flush=True)


def restore():
    # Restore a real dump in an isolated database while the release is drained.
    backup = compose("exec", "-T", "postgres", "pg_dump", "-U", "postgres", "gateway")
    sql("CREATE DATABASE recovered OWNER gateway_b;")
    recovered = [*PSQL, "-d", "recovered"]
    compose(*recovered, data=backup)
    assert compose(*recovered, data="""SELECT EXISTS (SELECT FROM "OpenIddictTokens")
        AND EXISTS (SELECT FROM backend_auth.continuations) AND EXISTS (SELECT FROM "DataProtectionKeys")""") == "t"
    assert compose(*recovered, data=Path("scripts/invalidate-restored-state.sql").read_text()) == "t"
    assert sql("SELECT identity_id FROM backend_auth.deployment") != compose(
        *recovered, data="SELECT identity_id FROM backend_auth.deployment")
    print("Separate PostgreSQL restore and invalidation passed.", flush=True)


def live_profile():
    # Resolve the production overlays without mounting or reading any host files.
    image = "registry.example.org/mcpgateway@sha256:" + "a" * 64
    env = {"PATH": os.environ["PATH"], "LOCAL_UID": "1000980001", "MCPGATEWAY_LOCAL_DIR": "/synthetic",
           "MCPGATEWAY_TLS_DIR": "/synthetic/tls", "MCPGATEWAY_IMAGE": image}
    for rotation in ([], ["-f", "compose.rotation.yaml"]):
        manifest = json.loads(subprocess.check_output([
            "docker", "compose", "--env-file", "/dev/null", "-p", PROJECT, "-f", "compose.yaml",
            "-f", "compose.https.yaml", "-f", "compose.deployment.yaml", *rotation, "-f", "compose.release.yaml",
            "config", "--format", "json"], env=env))
        server = manifest["services"]["portal"]
        assert server["image"] == image and not server.get("build") and not server.get("ports")
        mounted = {"portal.pfx", "oauth_database", "oauth_signing.pfx", "oauth_encryption.pfx", "entra_proxy_secret"}
        if rotation:
            mounted.update(["oauth_signing_previous.pfx", "oauth_encryption_previous.pfx"])
        assert {file["target"] for file in server["secrets"]} == {"/run/secrets/" + name for name in mounted}


def exercise():
    live_profile()
    paths, files = validate()
    compose("up", "--build", "--wait", "--wait-timeout", "90")
    compose("run", "--build", "--rm", "-T", "--no-deps", "probe")
    info, = json.loads(run("docker", "inspect", compose("ps", "-q", "portal")))
    assert not info["HostConfig"]["PortBindings"]
    assert info["Config"]["User"] == "1000980001:0" and info["HostConfig"]["ReadonlyRootfs"]
    assert {m["Destination"] for m in info["Mounts"] if not m["RW"]} == set(paths.values())
    for setting, path in paths.items():
        assert setting + "=" + path in info["Config"]["Env"]
    for filename, value in files.items():
        path = paths["ConfigDirectory"] + "/" + filename
        assert compose("exec", "-T", "portal", "cat", path) == value.strip()
    assert compose("exec", "-T", "portal", "sh", "-c",
                   'stat -c %a "$SecretDirectory"/* | sort -u') == "440"
    output = portal("--validate")
    common = "https://" + AUTH + "/signin-backend"
    assert "advertised response iss: " + common + "\n" in output
    assert common + "/87c63625eca58aae8dcdaed647b9f5f2dee9f27d0ae35f58901fa90953a85715" in output
    keys = sql("""SELECT md5(string_agg("Xml",' ' ORDER BY "Id")) FROM "DataProtectionKeys" """)
    assert keys
    portal("--cleanup-preview", fingerprint(), fail=True)
    role_change()
    mapping_roundtrip(files)
    fixture("Path('/files/entra_proxy_secret').rename('/files/absent')")
    portal("--validate", fail=True)
    compose("up", "-d", "--no-deps", "portal")
    for _ in range(25):
        result = compose("exec", "-T", "portal", "sh", "-c",
                         "wget -SO/dev/null http://127.0.0.1:8080/health/ready 2>&1 || true")
        if "503" in result:
            break
        time.sleep(0.25)
    else:
        raise AssertionError("Missing credentials did not fail readiness")
    compose("stop", "portal")
    fixture("Path('/files/absent').rename('/files/entra_proxy_secret')")
    compose("run", "--rm", "--no-deps", "-T", "fixtures", "rotate")
    start(2)
    assert keys == sql("""SELECT md5(string_agg("Xml",' ' ORDER BY "Id")) FROM "DataProtectionKeys" """)
    compose("run", "--rm", "-T", "--no-deps", "probe")
    forwarding()
    sql("""
        INSERT INTO backend_auth.continuations ("Id","Payload","ExpiresAt")
        VALUES ('expired','seeded-expired',now()-interval '1 minute'), ('active','seeded-active',now()+interval '1 hour');
        INSERT INTO "Interactions" ("Id","Payload","ExpiresAt") VALUES ('expired','seeded-expired',now()-interval '1 minute');
        """)
    for _ in range(75):
        if sql("""SELECT NOT EXISTS (SELECT FROM backend_auth.continuations WHERE "Id"='expired')
            AND NOT EXISTS (SELECT FROM "Interactions" WHERE "Id"='expired')""") == "t":
            break
        time.sleep(1)
    else:
        raise AssertionError("Idle cleanup did not run")
    compose("stop", "portal")
    restore()
    retire()
    assert "seeded-" not in compose("logs", "portal")
    compose("stop", "postgres")
    start()
    print("Direct-only operation with PostgreSQL stopped passed.", flush=True)


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Enable assertions.")
    try:
        exercise()
    finally:
        compose("--profile", "checks", "down", "--volumes", "--rmi", "local")
